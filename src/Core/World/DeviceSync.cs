using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Shared state of doors, toggles and levers. The machine where the player acts runs the events (counters, sounds,
/// the door's own events); the other machines receive only the resulting state and apply it silently, so nothing runs
/// twice. A lever's snap events run only on the machine that holds it.
/// </summary>
public class DeviceSync : Singleton<DeviceSync>, ISyncModule {
	public const byte KIND_DOOR = 22;    // ulong key, bool open
	public const byte KIND_TOGGLE = 23;  // ulong key, byte type (0 UT_Toggle, 1 CL_ToggleButton), bool on
	public const byte KIND_LEVER = 24;   // ulong key, float angle

	private const float LEVER_HZ = 0.1f;
	private const float LEVER_STEP = 0.5f;     // degrees before a lever angle is sent
	private const float REMOTE_LEVER_HOLD = 0.5f; // seconds a lever stays remote-driven after its last packet
	private const float REFRESH = 2f;

	internal static bool DoorIsOpenState(UT_Door door) => DoorOpen(door);
	internal static bool ToggleOnState(UT_Toggle toggle) => ToggleActive(toggle);

	private static readonly AccessTools.FieldRef<UT_Door, bool> DoorOpen = AccessTools.FieldRefAccess<UT_Door, bool>("open");
	private static readonly AccessTools.FieldRef<UT_Toggle, bool> ToggleActive = AccessTools.FieldRefAccess<UT_Toggle, bool>("active");
	private static readonly AccessTools.FieldRef<CL_HoldLever, float> LeverAngle = AccessTools.FieldRefAccess<CL_HoldLever, float>("currentAngle");

	/// <summary>True while a remote state is being applied: no echo, and the door events stay silent.</summary>
	public static bool Applying { get; private set; }

	private readonly Dictionary<ulong, CL_HoldLever> _levers = new();
	private readonly Dictionary<ulong, float> _leverLastSent = new();
	private readonly Dictionary<ulong, float> _remoteLeverTime = new();
	private readonly TickTimer _leverTick = new TickTimer(LEVER_HZ, true);
	private readonly TickTimer _refreshTick = new TickTimer(REFRESH, true);

	public string ModuleName => "DeviceSync";
	public bool IsEnabled { get; set; } = true;

	private DeviceSync() { }

	public void OnResetMap() { _levers.Clear(); _leverLastSent.Clear(); _remoteLeverTime.Clear(); }
	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	private static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));

	/// <summary>A lever moved by another machine's packets recently: its snap events run over there.</summary>
	internal static bool IsRemoteDriven(CL_HoldLever lever) =>
		Instance._remoteLeverTime.TryGetValue(KeyOf(lever), out float t) && Time.unscaledTime - t < REMOTE_LEVER_HOLD;

	public void SyncUpdate(float deltaTime) {
		if (_refreshTick.TryTick()) {
			_levers.Clear();
			foreach (var lever in UnityEngine.Object.FindObjectsOfType<CL_HoldLever>(true)) _levers[KeyOf(lever)] = lever;
		}
		if (!_leverTick.TryTick()) return;
		foreach (var kv in _levers) {
			var lever = kv.Value;
			if (lever == null || IsRemoteDriven(lever)) continue;
			float angle = LeverAngle(lever);
			if (_leverLastSent.TryGetValue(kv.Key, out float last) && Mathf.Abs(angle - last) < LEVER_STEP) continue;
			_leverLastSent[kv.Key] = angle;
			if (!MPCore.CanSync) continue;
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_LEVER);
			writer.Put(kv.Key);
			writer.Put(angle);
			MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
		}
	}

	internal static void SendDoor(UT_Door door, bool open) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_DOOR);
		writer.Put(KeyOf(door));
		writer.Put(open);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	internal static void SendToggle(Component toggle, byte type, bool on) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_TOGGLE);
		writer.Put(KeyOf(toggle));
		writer.Put(type);
		writer.Put(on);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	private static void ApplyDoor(UT_Door door, bool open) {
		var openEvent = door.openEvent;
		var closeEvent = door.closeEvent;
		Applying = true;
		try {
			door.openEvent = new UnityEvent();
			door.closeEvent = new UnityEvent();
			if (open) door.Open(); else door.Close();
		} finally {
			door.openEvent = openEvent;
			door.closeEvent = closeEvent;
			Applying = false;
		}
	}

	private static void ApplyToggle(UT_Toggle toggle, bool on) {
		var activate = toggle.activateEvent;
		var deactivate = toggle.deactivateEvent;
		Applying = true;
		try {
			toggle.activateEvent = new UnityEvent();
			toggle.deactivateEvent = new UnityEvent();
			toggle.SetState(on);
		} finally {
			toggle.activateEvent = activate;
			toggle.deactivateEvent = deactivate;
			Applying = false;
		}
	}

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			ulong key = reader.GetULong();
			if (kind == KIND_DOOR) {
				bool open = reader.GetBool();
				foreach (var door in UnityEngine.Object.FindObjectsOfType<UT_Door>(true)) {
					if (KeyOf(door) == key) { ApplyDoor(door, open); return; }
				}
				return;
			}
			if (kind == KIND_TOGGLE) {
				byte type = reader.GetByte();
				bool on = reader.GetBool();
				if (type == 0) {
					foreach (var toggle in UnityEngine.Object.FindObjectsOfType<UT_Toggle>(true)) {
						if (KeyOf(toggle) == key) { ApplyToggle(toggle, on); return; }
					}
				} else {
					foreach (var button in UnityEngine.Object.FindObjectsOfType<CL_ToggleButton>(true)) {
						if (KeyOf(button) == key) { Applying = true; try { button.SetStateWithoutEvent(on); } finally { Applying = false; } return; }
					}
				}
				return;
			}
			if (kind == KIND_LEVER) {
				float angle = reader.GetFloat();
				if (!_levers.TryGetValue(key, out var lever) || lever == null) return;
				_remoteLeverTime[key] = Time.unscaledTime;
				lever.ForceAngle(angle);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[DeviceSync] packet {kind}: {ex}");
		}
	}
}

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Open))]
public static class Patch_DeviceSync_DoorOpen {
	private static bool Prefix(UT_Door __instance, out bool __state) { __state = DeviceSync.DoorIsOpenState(__instance); return true; }
	private static void Postfix(UT_Door __instance, bool __state) {
		if (!DeviceSync.Applying && !ButtonSync.Applying && !__state && DeviceSync.DoorIsOpenState(__instance)) DeviceSync.SendDoor(__instance, true);
	}
	
}

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Close))]
public static class Patch_DeviceSync_DoorClose {
	private static bool Prefix(UT_Door __instance, out bool __state) { __state = DeviceSync.DoorIsOpenState(__instance); return true; }
	private static void Postfix(UT_Door __instance, bool __state) {
		if (!DeviceSync.Applying && !ButtonSync.Applying && __state && !DeviceSync.DoorIsOpenState(__instance)) DeviceSync.SendDoor(__instance, false);
	}
	
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.SetState))]
public static class Patch_DeviceSync_UTToggle {
	private static void Postfix(UT_Toggle __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 0, DeviceSync.ToggleOnState(__instance));
	}
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.Toggle))]
public static class Patch_DeviceSync_UTToggleFlip {
	private static void Postfix(UT_Toggle __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 0, DeviceSync.ToggleOnState(__instance));
	}
}

[HarmonyPatch(typeof(CL_ToggleButton), nameof(CL_ToggleButton.SetState))]
public static class Patch_DeviceSync_ToggleButton {
	private static void Postfix(CL_ToggleButton __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 1, __instance.state);
	}
}

[HarmonyPatch(typeof(CL_ToggleButton), nameof(CL_ToggleButton.Interact), new Type[0])]
public static class Patch_DeviceSync_ToggleButtonPress {
	private static void Postfix(CL_ToggleButton __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 1, __instance.state);
	}
}

// snap events (counters, door openers) run where the lever is held, not where its angle arrives
[HarmonyPatch(typeof(CL_HoldLever.SnapPoint), nameof(CL_HoldLever.SnapPoint.OnEnterState))]
public static class Patch_DeviceSync_SnapEnter {
	private static bool Prefix(CL_HoldLever lever) => !DeviceSync.IsRemoteDriven(lever);
}

[HarmonyPatch(typeof(CL_HoldLever.SnapPoint), nameof(CL_HoldLever.SnapPoint.OnExitState))]
public static class Patch_DeviceSync_SnapExit {
	private static bool Prefix(CL_HoldLever lever) => !DeviceSync.IsRemoteDriven(lever);
}
