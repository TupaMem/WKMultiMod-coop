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
/// Shared replay of a few object calls, by path key. The machine that makes a call sends its row (which call) and the
/// object's key; the others repeat the call under ButtonSync.Replay. A call that changes state elsewhere is not replayed
/// as a whole: that state comes from its own sync (counters, doors, timers), so the others run only the parts that are
/// not synced. Rows:
/// - a blossom's kill (ENV_SignalOrchid_Blossom): its animation, sound, handhold and hiding play on the others, but its
///   controller's events do not (the vine growth has its own row, and counters come from DeviceSync);
/// - a vine's growth (ENV_SignalOrchid_VineFlower.GrowAlongSpline): the machine where it grows sends it, and the others
///   grow it from the packet. A replayed chain does not grow a vine by itself, so the vine does not grow twice.
/// - an explosion (UT_Explosion): the blast point and name follow the key, and the others replay its world part
///   (ExplosionSync).
/// A new call is one row here and one patch on its method.
/// </summary>
public static class CallSync {
	public const byte KIND_CALL = 39; // byte row, ulong path key
	internal const byte ROW_BLOSSOM_KILL = 0;
	internal const byte ROW_VINE_GROW = 1;
	internal const byte ROW_EXPLOSION = 2;

	private static readonly SyncIndex<UT_Damage> _blossoms = new(d => PropSync.KeyOf(d));
	private static readonly SyncIndex<ENV_SignalOrchid_VineFlower> _vines = new(v => PropSync.KeyOf(v));

	// true while a replayed blossom kill runs: the controller's events are skipped on this machine
	internal static bool InBlossomKill;
	// true while a vine's growth is replayed from its own row: the one growth that a replayed chain may run
	internal static bool DeliveringGrowth;

	// true while any sync replays a change here: what runs now is the other machine's, so it is not sent back
	internal static bool Replaying => ButtonSync.Applying || TimerSync.Applying || DeviceSync.Applying || SequenceSync.RemoteRun || DenizenVisualSync.Applying;

	internal static bool IsBlossom(Component c) => MPUtil.BuildFullPath(c.transform).Contains("SignalOrchid_Blossom");

	internal static void Send(byte row, Component target, Action<DataWriter>? payload = null) {
		if (!MPCore.CanSync || Replaying) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_CALL);
		writer.Put(row);
		writer.Put(PropSync.KeyOf(target));
		payload?.Invoke(writer);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	public static void Handle(DataReader reader) {
		byte row = reader.GetByte();
		ulong key = reader.GetULong();
		if (row == ROW_BLOSSOM_KILL) {
			_blossoms.Apply(key, blossom => {
				if (!Traverse.Create(blossom).Field("dead").GetValue<bool>()) ButtonSync.Replay(() => KillBlossom(blossom));
			});
		} else if (row == ROW_VINE_GROW) {
			_vines.Apply(key, vine => ButtonSync.Replay(() => GrowVine(vine)));
		} else if (row == ROW_EXPLOSION) {
			ExplosionSync.Handle(key, reader);
		}
	}

	private static void KillBlossom(UT_Damage blossom) {
		InBlossomKill = true;
		try { blossom.Kill(); } finally { InBlossomKill = false; }
	}

	private static void GrowVine(ENV_SignalOrchid_VineFlower vine) {
		DeliveringGrowth = true;
		try { vine.GrowAlongSpline(); } finally { DeliveringGrowth = false; }
	}
}

// a blossom's kill is sent by the machine where it died; the replays of it are not sent back (CallSync.Replaying)
[HarmonyPatch(typeof(UT_Damage), nameof(UT_Damage.Kill))]
public static class Patch_CallSync_Kill {
	private static void Postfix(UT_Damage __instance) {
		try {
			if (CallSync.IsBlossom(__instance)) CallSync.Send(CallSync.ROW_BLOSSOM_KILL, __instance);
		} catch (Exception ex) {
			MPMain.LogError($"[CallSync] kill: {ex}");
		}
	}
}

[HarmonyPatch(typeof(ENV_SignalOrchid_VineFlower), nameof(ENV_SignalOrchid_VineFlower.GrowAlongSpline))]
public static class Patch_CallSync_Grow {
	// a replayed chain reaches the growth too (a blossom's, a button's): the sender's packet brings it, so this call is skipped
	private static bool Prefix() => !CallSync.Replaying || CallSync.DeliveringGrowth;

	private static void Postfix(ENV_SignalOrchid_VineFlower __instance) {
		try {
			// shortcut: a delayed controller event started by a replayed chain runs its growth outside the replay, so the vine
			// can grow twice on the others; guard that delayed call when it is seen
			CallSync.Send(CallSync.ROW_VINE_GROW, __instance);
		} catch (Exception ex) {
			MPMain.LogError($"[CallSync] grow: {ex}");
		}
	}
}

// a replayed blossom kill plays its animation, sound and hiding, but not its controller's events (growth, counters, toggles)
[HarmonyPatch(typeof(UT_EventController), nameof(UT_EventController.PlayEvent))]
public static class Patch_CallSync_PlayEvent {
	private static bool Prefix() => !CallSync.InBlossomKill;
}

[HarmonyPatch(typeof(UT_EventController), nameof(UT_EventController.PlayAllEvents))]
public static class Patch_CallSync_PlayAllEvents {
	private static bool Prefix() => !CallSync.InBlossomKill;
}
