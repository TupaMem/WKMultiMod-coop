using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using Object = UnityEngine.Object;

namespace WKMPMod.World;

/// <summary>
/// World buttons run their UnityEvents (doors, elevators, counters) only on the machine that pressed them. A press is
/// broadcast by the button's hierarchy path and replayed on every other client's copy. Personal machines (vendors,
/// traders, items) stay local.
/// </summary>
public static class ButtonSync {
	public const byte KIND_PRESS = 17;
	public const byte KIND_HOLD_DONE = 18;

	// presses of buttons whose tile is not generated yet on this client, replayed when the button starts
	private static readonly HashSet<ulong> _pending = new();

	/// <summary>A remote press is being replayed: do not echo it and do not forward its mass events again.</summary>
	public static bool Applying { get; private set; }

	public static void Clear() => _pending.Clear();

	private static ulong Key(Component button) => MPUtil.Hash64(MPUtil.BuildFullPath(button.transform));

	private static bool IsShared(Component b) =>
		b.GetComponentInParent<Item_Object>(true) == null
		&& b.GetComponentInParent<ENT_Player>(true) == null
		&& b.GetComponentInParent<ENV_VendingMachine>(true) == null
		&& b.GetComponentInParent<ENV_Vendor_Event>(true) == null
		&& b.GetComponentInParent<ENV_Vendor_Disk>(true) == null
		&& b.GetComponentInParent<ENV_ATM>(true) == null
		&& b.GetComponentInParent<ENV_Recycler>(true) == null
		&& b.GetComponentInParent<ENV_Barterer>(true) == null
		&& b.GetComponentInParent<ENV_RoachTrader>(true) == null
		&& b.GetComponentInParent<ENV_RhoAltar>(true) == null
		&& b.GetComponentInParent<ENV_ArtifactDevice>(true) == null
		&& !IsComputerControl(b)
		// toggles send their state (DeviceSync): replaying the press would run their events twice
		&& b is not CL_ToggleButton
		&& !DrivesSyncedState(b);

	/// <summary>A button whose events only change doors, toggles or counters: those changes are sent as state (DeviceSync).</summary>
	private static bool DrivesSyncedState(Component b) {
		if (b is not CL_Button button || button.activeEvent == null) return false;
		for (int i = 0; i < button.activeEvent.GetPersistentEventCount(); i++) {
			var target = button.activeEvent.GetPersistentTarget(i);
			if (target is UT_Door || target is UT_Toggle || target is UT_Counter) return true;
		}
		return false;
	}

	/// <summary>
	/// A key of a computer console: its event starts the desktop (OS_Computer_Interface.ActivateComputer), which moves and
	/// locks the presser at the seat. Only the presser may run it, so such buttons are not synced.
	/// </summary>
	private static bool IsComputerControl(Component b) {
		if (b is not CL_Button button || button.activeEvent == null) return false;
		for (int i = 0; i < button.activeEvent.GetPersistentEventCount(); i++) {
			var target = button.activeEvent.GetPersistentTarget(i);
			if (target is OS_Computer_Interface || target is OS_Manager) return true;
		}
		return false;
	}

	internal static void Send(byte kind, Component button) {
		if (Applying || !MPCore.CanSync || MassSync.InRemoteModelZone || !IsShared(button)) return;
		MPMain.LogInfo($"[ButtonSync] send press {kind} {button.name}");
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(kind);
		writer.Put(Key(button));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	public static void Handle(byte kind, DataReader reader) {
		ulong key = reader.GetULong();
		if (kind == KIND_PRESS) {
			foreach (var button in Object.FindObjectsOfType<CL_Button>(true)) {
				if (Key(button) != key) continue;
				MPMain.LogInfo($"[ButtonSync] replay press {button.name}");
				Replay(() => button.Interact());
				return;
			}
			_pending.Add(key);
			return;
		}
		foreach (var hold in Object.FindObjectsOfType<CL_HoldButton>(true)) {
			if (Key(hold) != key) continue;
			if (hold.hasFinished) return;
			Replay(() => {
				hold.hasFinished = true;
				if (hold.disableOnFinish) hold.canUse = false;
				hold.finishEvent.Invoke();
			});
			return;
		}
	}

	internal static void ReplayPending(CL_Button button) {
		if (_pending.Count == 0 || !_pending.Remove(Key(button))) return;
		Replay(() => button.Interact());
	}

	private static void Replay(Action action) {
		Applying = true;
		try {
			action();
		} catch (Exception ex) {
			MPMain.LogError($"[ButtonSync] replay: {ex}");
		} finally {
			Applying = false;
		}
	}
}

[HarmonyPatch(typeof(CL_Button), nameof(CL_Button.Interact), new Type[0])]
public static class Patch_ButtonSync_Press {
	private static readonly AccessTools.FieldRef<CL_Button, int> Presses =
		AccessTools.FieldRefAccess<CL_Button, int>("presses");

	private static void Prefix(CL_Button __instance, out int __state) => __state = Presses(__instance);

	// only a press the button accepted (cooldown, max presses, active) is sent
	private static void Postfix(CL_Button __instance, int __state) {
		try {
			if (Presses(__instance) != __state) ButtonSync.Send(ButtonSync.KIND_PRESS, __instance);
		} catch (Exception ex) {
			MPMain.LogError($"[ButtonSync] press: {ex}");
		}
	}
}

[HarmonyPatch(typeof(CL_Button), "Start")]
public static class Patch_ButtonSync_Start {
	private static void Postfix(CL_Button __instance) {
		try {
			ButtonSync.ReplayPending(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[ButtonSync] pending: {ex}");
		}
	}
}

[HarmonyPatch(typeof(CL_HoldButton), nameof(CL_HoldButton.Update))]
public static class Patch_ButtonSync_Hold {
	private static void Prefix(CL_HoldButton __instance, out bool __state) => __state = __instance.hasFinished;

	private static void Postfix(CL_HoldButton __instance, bool __state) {
		try {
			if (!__state && __instance.hasFinished) ButtonSync.Send(ButtonSync.KIND_HOLD_DONE, __instance);
		} catch (Exception ex) {
			MPMain.LogError($"[ButtonSync] hold: {ex}");
		}
	}
}

/// <summary>
/// A remote press replays the button's events here, so a teleport in those events would move this client's own player
/// too. The presser moves itself; the replay must not.
/// </summary>
[HarmonyPatch(typeof(UT_Teleport), nameof(UT_Teleport.Teleport), new Type[] { typeof(Transform) })]
public static class Patch_ButtonSync_Teleport {
	private static bool Prefix(UT_Teleport __instance) {
		if (!ButtonSync.Applying) return true;
		MPMain.LogInfo($"[ButtonSync] skipped teleport {__instance.name} during a remote press replay");
		return false;
	}
}
