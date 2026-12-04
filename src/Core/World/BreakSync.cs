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
/// Breakable objects (crates and other CL_Prop with hideOnKill, breakable handholds such as boards). The machine that
/// breaks an object sends its path key; the others hide it. Only the hiding is replayed: the break events of the
/// original (loot drops, slip events) run on the breaking machine alone, and their items come through ItemSync.
/// </summary>
public static class BreakSync {
	public const byte KIND_BREAK = 21;

	internal static void Send(Component breakable) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BREAK);
		writer.Put(PropSync.KeyOf(breakable));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[BreakSync] broke {breakable.name}");
	}

	// boards (CL_Handhold_Breakable) are not props: they are found by their key here
	private static readonly SyncIndex<CL_Handhold_Breakable> _boards = new(b => PropSync.KeyOf(b));

	public static void Handle(DataReader reader) {
		ulong key = reader.GetULong();
		GameObject target = PropSync.Instance.BreakableObjectOf(key);
		if (target != null) {
			Hide(target);
			return;
		}
		_boards.Apply(key, board => Hide(board.gameObject));
	}

	private static void Hide(GameObject target) {
		target.SetActive(false);
		MPMain.LogInfo($"[BreakSync] hidden {target.name}");
	}
}

[HarmonyPatch(typeof(CL_Handhold_Breakable), nameof(CL_Handhold_Breakable.Break))]
public static class Patch_BreakSync_Board {
	private static void Postfix(CL_Handhold_Breakable __instance) {
		try {
			if (__instance.hideOnBreak) BreakSync.Send(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[BreakSync] board: {ex}");
		}
	}
}
