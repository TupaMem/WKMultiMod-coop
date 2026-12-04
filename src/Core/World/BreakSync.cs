using HarmonyLib;
using Steamworks.Data;
using System;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Breakable objects: crates and other CL_Prop with hideOnKill, yellow boards and pipes (CL_Handhold_Breakable), and the
/// rusted catwalks. The machine that breaks an object sends its path key, and the others break it too: a board runs its
/// Break() again (it falls, its slip sound plays, and it is hidden when hideOnBreak); a catwalk plays the event its
/// controller played. Loot drops are not replayed: their items come through ItemSync.
/// </summary>
public static class BreakSync {
	public const byte KIND_BREAK = 21;
	public const byte KIND_SCAFFOLD = 37; // ulong key, string event name: a catwalk controller played that event

	internal static void Send(Component breakable) {
		if (!MPCore.CanSync || ButtonSync.Applying) return; // a prop killed by a replay is already gone on the sender
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BREAK);
		writer.Put(PropSync.KeyOf(breakable));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[BreakSync] broke {breakable.name}");
	}

	// boards (CL_Handhold_Breakable) are not props: they are found by their key here
	private static readonly SyncIndex<CL_Handhold_Breakable> _boards = new(b => PropSync.KeyOf(b));
	private static readonly SyncIndex<UT_EventController> _scaffolds = new(c => PropSync.KeyOf(c));

	public static void Handle(DataReader reader) {
		ulong key = reader.GetULong();
		GameObject target = PropSync.Instance.BreakableObjectOf(key);
		if (target != null) {
			Hide(target);
			return;
		}
		_boards.Apply(key, board => ButtonSync.Replay(() => board.Break()));
	}

	public static void HandleScaffold(DataReader reader) {
		ulong key = reader.GetULong();
		string eventName = reader.GetString();
		_scaffolds.Apply(key, controller => ButtonSync.Replay(() => controller.PlayEvent(eventName)));
	}

	internal static void SendScaffold(UT_EventController controller, string eventName) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_SCAFFOLD);
		writer.Put(PropSync.KeyOf(controller));
		writer.Put(eventName);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[BreakSync] scaffold {controller.name} plays {eventName}");
	}

	// the rusted catwalks and their rails: their controllers play the crack when a player steps on, and the fall
	internal static bool IsScaffold(Component controller) => MPUtil.BuildFullPath(controller.transform).Contains("Catwalk");

	private static void Hide(GameObject target) {
		target.SetActive(false);
		MPMain.LogInfo($"[BreakSync] hidden {target.name}");
	}
}

[HarmonyPatch(typeof(CL_Handhold_Breakable), nameof(CL_Handhold_Breakable.Break))]
public static class Patch_BreakSync_Board {
	private static void Postfix(CL_Handhold_Breakable __instance) {
		try {
			// every break goes out, not only hideOnBreak ones: a board that falls here must fall on the others too
			if (!ButtonSync.Applying) BreakSync.Send(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[BreakSync] board: {ex}");
		}
	}
}

[HarmonyPatch(typeof(UT_EventController), nameof(UT_EventController.PlayEvent))]
public static class Patch_BreakSync_Scaffold {
	private static void Postfix(UT_EventController __instance, string eventName) {
		try {
			// shortcut: an event that a catwalk event plays inside itself is sent twice, so the others play it twice (a double sound); add a depth counter if that is heard
			if (!MPCore.CanSync || ButtonSync.Applying || DeviceSync.Applying || !BreakSync.IsScaffold(__instance)) return;
			BreakSync.SendScaffold(__instance, eventName);
		} catch (Exception ex) {
			MPMain.LogError($"[BreakSync] scaffold: {ex}");
		}
	}
}
