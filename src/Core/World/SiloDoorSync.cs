using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// SiloDoor (hermetic door) co-op rule and the locked-out phantom mass.
/// <para>
/// The prefab has a "Close Trigger" (<see cref="UT_TriggerZone"/> -> animator "close:true") above the door and a
/// "FailuretoAscendTrigger" below it (<see cref="UT_TriggerZone"/> -> <see cref="UT_GooController.SetSpeed"/> 3 +
/// ACH_LOCKEDOUT). Vanilla closes the door when the first player passes; here a player's entry only reports the
/// crossing to the host. The host closes the door once every living main-route player (not in a shortcut, not a
/// ghost) has crossed, and broadcasts the close; each client then runs the original close animation.
/// </para>
/// <para>
/// A player below the door when it closes enters the original failure trigger. That player switches to a local
/// phantom mass (the original local <see cref="DEN_DeathFloor"/>, starting from the shared height), so the trap's
/// <c>SetSpeed(3)</c> runs locally and never reaches the shared mass; it can kill only that player. The phantom
/// ends on death or on a scene/level change (the door does not reopen).
/// </para>
/// </summary>
public class SiloDoorSync : Singleton<SiloDoorSync>, ISyncModule {
	private const string CLOSE_TRIGGER = "Close Trigger";
	private const string FAILURE_TRIGGER = "FailuretoAscendTrigger";
	private const float PASSED_MARGIN = 2f;
	// a remote shortcut flag older than this is not trusted: the door waits for that player instead of closing on them
	private const float SHORTCUT_FRESH = 1.5f;

	// local doors already reported to the host in this scene
	private readonly HashSet<ulong> _reported = new();
	// host: players that crossed each door
	private readonly Dictionary<ulong, HashSet<IDType>> _passed = new();
	// host: world height of each door, used to treat players already above it as passed (shortcut merge, teleport)
	private readonly Dictionary<ulong, float> _doorY = new();
	// host: level ordinal of each door; players in an earlier level have not passed it
	private readonly Dictionary<ulong, int> _doorLevel = new();
	// doors closed in this run; kept across scene loads so a reloaded door closes on first touch too
	private readonly HashSet<ulong> _closed = new();

	private UT_TriggerZone? _phantomZone;
	private readonly TickTimer _recheckTick = new TickTimer(1f, true, staggered: true);

	public string ModuleName => "SiloDoor";
	public bool IsEnabled { get; set; } = true;

	private SiloDoorSync() { }

	#region[ISyncModule]

	public void ReadyUpdate(float deltaTime) {
		// host: the last player below may die, leave, finish or take a shortcut without crossing; close then too
		if (MPSteamworks.IsHost && _passed.Count > 0 && _recheckTick.TryTick()) RecheckOpenDoors();
		if (!MassSync.PhantomOwnership) return;
		var player = ENT_Player.GetPlayer();
		// the trap object is unloaded on a level change; the door never reopens, so the phantom only ends on death
		bool gone = _phantomZone == null || _phantomZone.gameObject == null;
		if (player == null || player.IsDead() || gone || MassSync.LocalOwnership) EndPhantom();
	}

	public void OnResetMap() {
		_reported.Clear();
		_passed.Clear();
		_doorY.Clear();
		_doorLevel.Clear();
		EndPhantom();
	}

	public void OnLeave() {
		_closed.Clear();
		OnResetMap();
	}

	public void OnEnd() => OnLeave();

	private void EndPhantom() {
		_phantomZone = null;
		if (!MassSync.PhantomOwnership) return;
		MassSync.PhantomOwnership = false;
		MPMain.LogInfo("[DoorSync] phantom mass ended");
	}

	#endregion

	#region[Trigger]

	/// <summary>Called by the UT_TriggerZone.OnTriggerEnter prefix. Returns true to run the vanilla trigger.</summary>
	public static bool OnTriggerEnter(UT_TriggerZone zone, Collider other) {
		try {
			if (!MassSync.SharedMode) return true;
			var player = ENT_Player.GetPlayer();
			if (player == null) return true;
			bool local = other != null && other.GetComponentInParent<ENT_Player>() == player;
			// a shortcut is another coordinate frame: its doors keep the vanilla first-player rule
			if (ShortcutMergeModule.ModeOn && ShortcutMergeModule.InSeparateFrame) return true;
			if (zone.name == FAILURE_TRIGGER) {
				// a remote player model must not speed up the local mass; the local mass owner handles its own
				if (!local || player.IsDead()) return false;
				Instance.BeginPhantom(zone);
				return true; // run the original SetSpeed(3) on the local phantom mass
			}
			if (zone.name != CLOSE_TRIGGER) {
				// any zone whose only action closes a UT_Door: the same rule as the silo door (closes after the last living player)
				if (!HasDoorClose(zone)) return true;
				if (!local || player.IsDead()) return false;
				Instance.ReportCrossing(zone);
				// the zone's other actions (sounds, activators) still run here; only its door closes wait for the host
				SuppressDoorClose = true;
				return true;
			}
			// SiloDoor variants and Door_Silo_Large: a "Close Trigger" under an animated door
			if (zone.transform.parent == null || zone.transform.parent.GetComponent<UT_SimpleAnimatorController>() == null) return true;
			// a remote model or a ghost must not close this client's door
			if (!local || player.IsDead()) return false;
			Instance.ReportCrossing(zone);
			return false; // the host decides when the last living player has crossed
		} catch (Exception ex) {
			MPMain.LogError($"[DoorSync] trigger: {ex}");
			return true;
		}
	}

	/// <summary>
	/// Called by the UT_PlayerTriggerRadius.RunEvent prefix. A radius whose event closes a door (the one-way vents of the
	/// endless transitions) follows the silo door rule: the whole event waits until every living player crossed, then the
	/// host's close runs it on every machine. Returns true to run the vanilla event.
	/// </summary>
	public static bool OnRadiusEnter(UT_PlayerTriggerRadius radius) {
		try {
			if (!MassSync.SharedMode || !HasDoorClose(radius.enterEvent)) return true;
			var player = ENT_Player.GetPlayer();
			if (player == null) return true;
			if (ShortcutMergeModule.ModeOn && ShortcutMergeModule.InSeparateFrame) return true;
			ulong key = MPUtil.Hash64(MPUtil.BuildFullPath(radius.transform));
			// the group already decided: a player arriving later runs the original event
			if (key == 0 || Instance._closed.Contains(key)) return true;
			// a ghost does not hold the group; its machine runs the event when the host closes the door
			if (!player.IsDead()) Instance.ReportCrossing(radius);
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[DoorSync] radius: {ex}");
			return true;
		}
	}

	private void BeginPhantom(UT_TriggerZone zone) {
		// a shortcut player already runs a local mass; its own trap stays local as in vanilla
		if (MassSync.LocalOwnership) return;
		_phantomZone = zone;
		if (MassSync.PhantomOwnership) return;
		MassSync.PhantomOwnership = true;
		MPMain.LogInfo("[DoorSync] phantom mass started");
	}

	private void ReportCrossing(Component zone) {
		ulong key = MPUtil.Hash64(MPUtil.BuildFullPath(zone.transform));
		if (key == 0) return;
		if (_closed.Contains(key)) {
			CloseLocal(key);
			return;
		}
		if (!_reported.Add(key)) return;
		int level = SeedSplit.Instance.OrdinalOf(zone.GetComponentInParent<M_Level>(true));
		MPMain.LogInfo($"[DoorSync] crossed {key:x} ordinal={level} {ShortcutMergeModule.DescribeCurrent()}");
		if (MPSteamworks.IsHost) HandleCross(MPSteamworks.UserSteamId, key, zone.transform.position.y, level);
		else SendCross(key, zone.transform.position.y, level);
	}

	private static void SendCross(ulong key, float doorY, int level) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.WorldStateSync);
		writer.Put(MassSync.KIND_DOOR_CROSS);
		writer.Put(key);
		writer.Put(doorY);
		writer.Put(level);
		MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
	}

	#endregion

	#region[Packets]

	/// <summary>Host: a player reports passing a door; closes it once every living main-route player has passed.</summary>
	public void HandleCross(IDType playerId, ulong key, float reportedY, int level) {
		if (!MPSteamworks.IsHost || key == 0) return;
		if (_closed.Contains(key)) {
			// a player that joined or reloaded after the close missed the broadcast; tell them now
			if (playerId != MPSteamworks.UserSteamId) SendClose(playerId, key);
			return;
		}
		if (!_doorY.TryGetValue(key, out float doorY)) _doorY[key] = doorY = reportedY;
		if (level >= 0) _doorLevel[key] = level;
		if (!_passed.TryGetValue(key, out var crossed)) _passed[key] = crossed = new HashSet<IDType>();
		crossed.Add(playerId);
		TryClose(key);
	}

	private void RecheckOpenDoors() {
		try {
			foreach (var key in new List<ulong>(_passed.Keys)) {
				if (!_closed.Contains(key)) TryClose(key);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[DoorSync] recheck: {ex}");
		}
	}

	private void TryClose(ulong key) {
		if (!_passed.TryGetValue(key, out var crossed) || !_doorY.TryGetValue(key, out float doorY)) return;
		if (!AllLivingPassed(crossed, doorY, _doorLevel.TryGetValue(key, out int doorLevel) ? doorLevel : -1)) return;
		LogCloseReasons(crossed, doorY);
		_closed.Add(key);
		CloseLocal(key);
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(MassSync.KIND_DOOR_CLOSE);
		writer.Put(key);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[DoorSync] door closed {key:x}");
	}

	/// <summary>Client: the host decided the door is closed; run the original close animation locally.</summary>
	public void HandleClose(ulong key) {
		if (MPSteamworks.IsHost || key == 0) return;
		_closed.Add(key);
		CloseLocal(key);
	}

	private static void SendClose(IDType target, ulong key) {
		var writer = GetWriter(MPSteamworks.UserSteamId, target, PacketType.WorldStateSync);
		writer.Put(MassSync.KIND_DOOR_CLOSE);
		writer.Put(key);
		MPSteamworks.Instance.SendToPeer(target, writer, SendType.Reliable);
	}

	private bool AllLivingPassed(HashSet<IDType> crossed, float doorY, int doorLevel) {
		var remote = RPManager.Instance.Players;
		foreach (var id in MPSteamworks.Instance.MemberIDs) {
			if (crossed.Contains(id)) continue;
			if (IsDead(id)) continue;
			// finished or quit to the menu: no longer in the run
			if (GhostSync.IsOutOfRun(id)) continue;
			if (id == MPSteamworks.UserSteamId) {
				if (MassSync.LocalOwnership) continue;
				var player = ENT_Player.GetPlayer();
				int own = MassSync.LocalOrdinal();
				if (doorLevel >= 0 && own >= 0 && own != doorLevel) {
					if (own > doorLevel) continue;
					return false;
				}
				if (player != null && player.transform.position.y > doorY + PASSED_MARGIN) continue;
				return false;
			}
			if (MassSync.Instance.IsSeparate(id, SHORTCUT_FRESH)) continue;
			// the reported level is reliable even when the remote model is stale or not loaded
			if (doorLevel >= 0 && MassSync.Instance.TryGetOrdinal(id, out int theirs) && theirs != doorLevel) {
				if (theirs > doorLevel) continue;
				return false;
			}
			// no model yet (still loading): it has not passed the door, unless its progress says it is past it.
			// (It used to be skipped here, so a player who had not loaded yet let the door close.)
			if (!remote.TryGetValue(id, out var container) || container == null
				|| !container.IsModelReady || container.PlayerObject == null) {
				if (doorLevel >= 0 && MassSync.Instance.TryGetOrdinal(id, out int ahead) && ahead > doorLevel) continue;
				return false;
			}
			// a player already above the door passed it in another way (shortcut merge, teleport) and must not block
			if (container.PlayerObject.transform.position.y > doorY + PASSED_MARGIN) continue;
			return false;
		}
		return true;
	}

	/// <summary>Why every member let the door close (diagnostics for the door rule).</summary>
	private void LogCloseReasons(HashSet<IDType> crossed, float doorY) {
		try {
			var parts = new List<string>();
			foreach (var id in MPSteamworks.Instance.MemberIDs) {
				string why = crossed.Contains(id) ? "crossed"
					: IsDead(id) ? "dead"
					: GhostSync.IsOutOfRun(id) ? "out of run"
					: id != MPSteamworks.UserSteamId && MassSync.Instance.IsSeparate(id, SHORTCUT_FRESH) ? "shortcut"
					: "above/unknown";
				if (id != MPSteamworks.UserSteamId) why += " (" + MassSync.Instance.ProgressInfo(id) + ")";
				parts.Add($"{id}:{why}");
			}
			MPMain.LogInfo($"[DoorSync] closing at y {doorY:0.#}: {string.Join(", ", parts)}");
		} catch { /* diagnostics only */ }
	}

	private static bool IsDead(IDType id) {
		if (id == MPSteamworks.UserSteamId) {
			var player = ENT_Player.GetPlayer();
			return player != null && player.IsDead();
		}
		return RPManager.Instance.Players.TryGetValue(id, out var container) && container != null && container.IsDead;
	}

	private static void CloseLocal(ulong key) {
		foreach (var radius in UnityEngine.Object.FindObjectsOfType<UT_PlayerTriggerRadius>(true)) {
			if (radius == null || !HasDoorClose(radius.enterEvent)) continue;
			if (MPUtil.Hash64(MPUtil.BuildFullPath(radius.transform)) != key) continue;
			// the held event as a whole: the door and the mass actions that belong to it, together on every machine
			radius.enterEvent.Invoke();
		}
		foreach (var trigger in UnityEngine.Object.FindObjectsOfType<UT_TriggerZone>(true)) {
			if (trigger == null) continue;
			if (MPUtil.Hash64(MPUtil.BuildFullPath(trigger.transform)) != key) continue;
			if (trigger.name == CLOSE_TRIGGER) {
				if (trigger.transform.parent == null) continue;
				// the original close animation; its close-end event enables the failure trigger below
				trigger.transform.parent.GetComponent<UT_SimpleAnimatorController>()?.SetAnimatorBool("close:true");
			} else if (HasDoorClose(trigger)) {
				// generic zone: the door's own close, idempotent when the door is already shut
				for (int i = 0; i < trigger.onEnter.GetPersistentEventCount(); i++) {
					if (trigger.onEnter.GetPersistentTarget(i) is UT_Door door && trigger.onEnter.GetPersistentMethodName(i) == nameof(UT_Door.Close)) door.Close();
				}
			}
		}
	}

	/// <summary>True while a zone that closes doors runs its onEnter on this machine: its UT_Door.Close calls are held.</summary>
	public static bool SuppressDoorClose { get; private set; }

	internal static void EndZoneEnter() => SuppressDoorClose = false;

	/// <summary>True if the zone's onEnter closes at least one UT_Door.</summary>
	private static bool HasDoorClose(UT_TriggerZone zone) => HasDoorClose(zone.onEnter);

	private static bool HasDoorClose(UnityEventBase? ev) {
		if (ev == null) return false;
		for (int i = 0; i < ev.GetPersistentEventCount(); i++) {
			if (ev.GetPersistentTarget(i) is UT_Door && ev.GetPersistentMethodName(i) == nameof(UT_Door.Close)) return true;
		}
		return false;
	}

	#endregion
}

[HarmonyPatch(typeof(UT_TriggerZone), "OnTriggerEnter")]
public static class Patch_SiloDoor_Enter {
	private static Exception? Finalizer(Exception? __exception) {
		SiloDoorSync.EndZoneEnter();
		return __exception;
	}

	private static bool Prefix(UT_TriggerZone __instance, Collider other) {
		try {
			return SiloDoorSync.OnTriggerEnter(__instance, other);
		} catch (Exception ex) {
			MPMain.LogError($"[DoorSync] enter prefix: {ex}");
			return true;
		}
	}
}

[HarmonyPatch(typeof(UT_PlayerTriggerRadius), "RunEvent")]
public static class Patch_SiloDoor_RadiusEnter {
	private static bool Prefix(UT_PlayerTriggerRadius __instance) => SiloDoorSync.OnRadiusEnter(__instance);
}
