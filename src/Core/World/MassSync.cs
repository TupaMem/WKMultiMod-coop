using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using static WorldLoader;

namespace WKMPMod.World;

/// <summary>
/// Shared mass (DEN_DeathFloor) ownership.
/// <para>
/// The host owns the shared state: absolute height, <c>speed</c>, <c>speedMult</c>, <c>active</c>, <c>hasStarted</c>.
/// It still runs the game's own <see cref="DEN_DeathFloor.Update"/> on its local floor, but with team inputs patched in:
/// travel distance = the fastest living player (mass wakes on the first player), speed growth threshold = the team
/// average, tile multiplier = the tile midway between the slowest and fastest living player, rubberband distance =
/// distance to the middle player instead of the host's own. The result is copied into the state and broadcast.
/// </para>
/// <para>
/// Clients mirror the received state into their own <see cref="DEN_DeathFloor"/> and do not simulate it locally.
/// Local mass changes (scripted events) are blocked for now and will be forwarded to the host by the mass-events step.
/// A client that receives nothing for <see cref="CLIENT_TIMEOUT"/> seconds falls back to the vanilla local simulation
/// (no host migration yet).
/// </para>
/// </summary>
public class MassSync : Singleton<MassSync>, ISyncModule {
	#region[Data]

	public const string LOBBY_FLAG = "mass sync";

	private const float STATE_HZ = 20f;
	private const float PROGRESS_HZ = 2f;
	private const float CLIENT_TIMEOUT = 3f;
	private const float PROGRESS_STALE = 10f;

	private const byte KIND_STATE = 0;     // host -> clients
	private const byte KIND_PROGRESS = 1;  // client -> host

	private const byte FLAG_ACTIVE = 1 << 0;
	private const byte FLAG_STARTED = 1 << 1;

	public readonly struct State {
		public readonly float Y;
		public readonly float Speed;
		public readonly float SpeedMult;
		public readonly bool Active;
		public readonly bool Started;

		public State(float y, float speed, float speedMult, bool active, bool started) {
			Y = y;
			Speed = speed;
			SpeedMult = speedMult;
			Active = active;
			Started = started;
		}
	}

	private struct Progress {
		public float Travel;
		public int Ordinal;
		public float Resist;
		public float SpeedMult;
		public float Slow;
		public float Time;
	}

	#endregion

	#region[State]

	/// <summary>Feature active: in a lobby whose host runs this version.</summary>
	public static bool SharedMode {
		get {
			if (!MPCore.IsInLobby) return false;
			if (MPSteamworks.IsHost) return true;
			return MPSteamworks.Instance?.LobbyData?.ContainsKey(LOBBY_FLAG) == true;
		}
	}

	/// <summary>Set by the shortcut module while this player runs its own local mass.</summary>
	public static bool LocalOwnership { get; set; }

	/// <summary>Shared mass mirrors/authority is in effect for the local player.</summary>
	public static bool Active => SharedMode && !LocalOwnership;

	/// <summary>True while DEN_DeathFloor.Update runs with team inputs patched in.</summary>
	public static bool InMassUpdate { get; internal set; }

	public bool HasState => _hasState;
	public LevelInfo? TeamLevel => _teamLevel;
	public float TeamTravelMax => _teamTravelMax;

	public string ModuleName => "MassSync";
	public bool IsEnabled { get; set; } = true;

	private State _state;
	private bool _hasState;
	private ushort _seq;
	private float _lastStateTime;

	private readonly TickTimer _stateTick = new TickTimer((int)STATE_HZ, true);
	private readonly TickTimer _progressTick = new TickTimer((int)PROGRESS_HZ, true);
	private readonly TickTimer _flagTick = new TickTimer(1f, true);

	private readonly Dictionary<IDType, Progress> _progress = new();

	// team metrics for the current host frame
	private int _memberCount = 1;
	private float _teamTravelMax;
	private float _teamTravelAvg;
	private float _midY;
	private Vector3 _midPos;
	private LevelInfo? _teamLevel;

	private MassSync() {
		EventBusNet.OnLobbyEntered += _ => PublishFlag();
	}

	private static void PublishFlag() {
		if (MPSteamworks.IsHost) MPSteamworks.Instance.SetLobbyData(LOBBY_FLAG, "1");
	}

	#endregion

	#region[Module lifecycle]

	public void ReadyUpdate(float deltaTime) {
		if (!MPCore.IsInLobby || !MPSteamworks.IsHost || !_flagTick.TryTick()) return;
		// safety net: the flag may not be in the lobby data if the lobby was created by a build without it
		if (MPSteamworks.Instance.LobbyData?.ContainsKey(LOBBY_FLAG) != true) PublishFlag();
	}

	public void SyncUpdate(float deltaTime) {
		if (!SharedMode) {
			ClearState();
			return;
		}
		// shortcut/local ownership: this player's mass is separate, so neither mirror nor broadcast it
		if (!Active) return;
		if (MPSteamworks.IsHost) {
			if (_hasState && _stateTick.TryTick()) BroadcastState();
			return;
		}
		// shortcut: no packet for too long -> vanilla local simulation until the host comes back
		if (_hasState && Time.unscaledTime - _lastStateTime > CLIENT_TIMEOUT) {
			_hasState = false;
			MPMain.LogWarning("[MassSync] host mass state timed out, local simulation restored");
		}
		if (_progressTick.TryTick()) SendProgress();
	}

	public void OnResetMap() {
		ClearState();
		_progress.Clear();
	}

	public void OnLeave() {
		OnResetMap();
		_seq = 0;
		LocalOwnership = false;
	}

	public void OnEnd() => OnLeave();

	private void ClearState() {
		_hasState = false;
		_teamLevel = null;
	}

	#endregion

	#region[Network]

	public void HandlePacket(IDType senderId, DataReader reader) {
		try {
			byte kind = reader.GetByte();
			if (kind == KIND_STATE) {
				if (senderId != MPSteamworks.Instance.HostSteamId) return;
				ushort seq = reader.GetUShort();
				if (_hasState && (short)(seq - _seq) <= 0) return;
				float y = reader.GetFloat();
				float speed = reader.GetFloat();
				float speedMult = reader.GetFloat();
				byte flags = reader.GetByte();
				_seq = seq;
				_state = new State(y, speed, speedMult,
					(flags & FLAG_ACTIVE) != 0, (flags & FLAG_STARTED) != 0);
				_hasState = true;
				_lastStateTime = Time.unscaledTime;
				return;
			}
			if (kind == KIND_PROGRESS) {
				if (!MPSteamworks.IsHost || senderId == MPSteamworks.UserSteamId) return;
				_progress[senderId] = new Progress {
					Ordinal = reader.GetInt(),
					Travel = reader.GetFloat(),
					Resist = reader.GetFloat(),
					SpeedMult = reader.GetFloat(),
					Slow = reader.GetFloat(),
					Time = Time.unscaledTime,
				};
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] packet: {ex}");
		}
	}

	private void BroadcastState() {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_STATE);
		writer.Put(_seq++);
		writer.Put(_state.Y);
		writer.Put(_state.Speed);
		writer.Put(_state.SpeedMult);
		byte flags = 0;
		if (_state.Active) flags |= FLAG_ACTIVE;
		if (_state.Started) flags |= FLAG_STARTED;
		writer.Put(flags);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	private void SendProgress() {
		var player = ENT_Player.GetPlayer();
		var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.WorldStateSync);
		writer.Put(KIND_PROGRESS);
		writer.Put(LocalOrdinal());
		writer.Put(CL_GameManager.GetPlayerTravelDistance());
		writer.Put(GetBuff(player, "massResist"));
		writer.Put(GetBuff(player, "massSpeedMult"));
		writer.Put(GetBuff(player, "massSlow"));
		MPSteamworks.Instance.SendToHost(writer, SendType.Unreliable);
	}

	private static float GetBuff(ENT_Player? player, string id) {
		try {
			return player != null ? player.curBuffs.GetBuff(id) : 0f;
		} catch {
			return 0f;
		}
	}

	#endregion

	#region[Host simulation]

	/// <summary>Snapshot of the host floor around one Update, used by the patch.</summary>
	public struct HostFrame {
		public bool Valid;
		public bool Client;
		public float Ease;
		public float Speed0;
		public float Y0;
	}

	/// <summary>Called before the host's DEN_DeathFloor.Update: patches team inputs into it.</summary>
	public HostFrame BeginHost(DEN_DeathFloor floor) {
		var frame = new HostFrame { Speed0 = floor.speed };
		try {
			// a save load hides the mass at y=-50 before calling LoadDataFromSave; keep the shared state instead
			if (_hasState && floor.transform.position.y < -40f) {
				var p = floor.transform.position;
				p.y = _state.Y;
				floor.transform.position = p;
			}
			frame.Y0 = floor.transform.position.y;
			ComputeTeam(floor);
			frame.Ease = floor.playerEaseHeight;
			// GetPlayerTravelDistance() returns the fastest living player; shift the growth threshold so that the
			// speed growth check compares it against the team average instead of the leader
			floor.playerEaseHeight = Mathf.Max(0f, frame.Ease + (_teamTravelMax - _teamTravelAvg));
			InMassUpdate = true;
			frame.Valid = true;
		} catch (Exception ex) {
			InMassUpdate = false;
			MPMain.LogError($"[MassSync] host frame: {ex}");
		}
		return frame;
	}

	/// <summary>Called after the host's DEN_DeathFloor.Update: fixes the rubberband distance and captures the state.</summary>
	public void EndHost(DEN_DeathFloor floor, in HostFrame frame) {
		if (!frame.Valid) return;
		try {
			CorrectRubberband(floor, frame);
			_state = new State(
				floor.transform.position.y,
				floor.speed,
				SpeedMultRef(floor),
				ActiveRef(floor),
				HasStartedRef(floor));
			_hasState = true;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] end host frame: {ex}");
		}
	}

	/// <summary>Restores the host floor fields changed for the patched Update.</summary>
	public void EndHostCleanup(DEN_DeathFloor floor, in HostFrame frame) {
		if (frame.Valid) floor.playerEaseHeight = frame.Ease;
		InMassUpdate = false;
	}

	/// <summary>
	/// Vanilla moved the floor by distance-to-host; scale that same delta to distance-to-middle.
	/// The game's own formula is reused through the ratio, so tile/buff/gamemode multipliers stay untouched.
	/// </summary>
	private void CorrectRubberband(DEN_DeathFloor floor, in HostFrame frame) {
		float y1 = floor.transform.position.y;
		float moved = y1 - frame.Y0;
		if (Mathf.Abs(moved) < 1e-6f || frame.Speed0 <= 0f) return;
		// these clamps move the floor after the movement integration, so the delta cannot be scaled
		if (CL_GameManager.HasActiveFlag("masshuntplayer")) return;
		var player = ENT_Player.GetPlayer();
		if (player != null) {
			float limit = GetBuff(player, "limitMassDistance");
			if (limit > 0f && player.transform.position.y - y1 > limit + 2f) return;
		}
		float localDist = PlayerDistanceRef(floor);
		float midDist = Mathf.Abs(frame.Y0 - _midY);
		float mult = floor.rubberbandMult;
		bool active = RubberbandActiveRef(floor);
		float localRate = Mathf.Max(frame.Speed0 * (active ? localDist * 0.07f * mult : 1f), frame.Speed0)
			* (localDist > 300f ? 4f : 1f);
		float midRate = Mathf.Max(frame.Speed0 * (active ? midDist * 0.07f * mult : 1f), frame.Speed0)
			* (midDist > 300f ? 4f : 1f);
		if (localRate <= 0f || Mathf.Approximately(localRate, midRate)) return;
		var p = floor.transform.position;
		p.y = frame.Y0 + moved * (midRate / localRate);
		floor.transform.position = p;
	}

	private void ComputeTeam(DEN_DeathFloor floor) {
		_memberCount = Mathf.Max(1, MPSteamworks.Instance.MemberIDs?.Count ?? 1);
		var local = ENT_Player.GetPlayer();
		bool localAlive = local != null && !local.IsDead();
		float localY = local != null ? local.transform.position.y : floor.transform.position.y;
		float localTravel = CL_GameManager.GetPlayerTravelDistance();
		int localOrdinal = LocalOrdinal();

		float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
		float sumX = 0f, sumZ = 0f;
		float sumTravel = 0f, maxTravel = 0f;
		int minOrdinal = int.MaxValue, maxOrdinal = int.MinValue;
		int count = 0;

		if (localAlive) {
			minY = maxY = localY;
			sumX = local.transform.position.x;
			sumZ = local.transform.position.z;
			sumTravel = maxTravel = localTravel;
			if (localOrdinal >= 0) minOrdinal = maxOrdinal = localOrdinal;
			count = 1;
		}

		foreach (var kvp in RPManager.Instance.Players) {
			var container = kvp.Value;
			if (container == null || !container.IsModelReady || container.IsDead || container.PlayerObject == null) continue;
			Vector3 pos = container.PlayerObject.transform.position;
			float travel;
			int ordinal;
			if (_progress.TryGetValue(kvp.Key, out var report) && Time.unscaledTime - report.Time <= PROGRESS_STALE) {
				travel = report.Travel;
				ordinal = report.Ordinal;
			} else {
				// no report yet: worlds share coordinates, so local progress + height difference is a usable estimate
				travel = Mathf.Max(0f, localTravel + (pos.y - localY));
				ordinal = OrdinalAt(pos);
			}
			minY = Mathf.Min(minY, pos.y);
			maxY = Mathf.Max(maxY, pos.y);
			sumX += pos.x;
			sumZ += pos.z;
			sumTravel += travel;
			maxTravel = Mathf.Max(maxTravel, travel);
			if (ordinal >= 0) {
				minOrdinal = Mathf.Min(minOrdinal, ordinal);
				maxOrdinal = Mathf.Max(maxOrdinal, ordinal);
			}
			count++;
		}

		if (count == 0) {
			// everybody is a ghost; keep the mass where it is
			_midY = floor.transform.position.y;
			_midPos = floor.transform.position;
			_teamTravelMax = localTravel;
			_teamTravelAvg = localTravel;
			_teamLevel = null;
			return;
		}

		_midY = (minY + maxY) * 0.5f;
		_midPos = new Vector3(sumX / count, _midY, sumZ / count);
		_teamTravelMax = maxTravel;
		_teamTravelAvg = sumTravel / count;

		int midOrdinal = minOrdinal <= maxOrdinal ? (minOrdinal + maxOrdinal) / 2 : -1;
		_teamLevel = FindLevel(midOrdinal);
	}

	private static LevelInfo? FindLevel(int ordinal) {
		var loader = WorldLoader.instance;
		var branch = loader?.currentBranch;
		if (ordinal >= 0 && branch?.levelTracker != null) {
			LevelInfo? best = null;
			int bestDiff = int.MaxValue;
			foreach (var info in branch.levelTracker) {
				var level = info?.GetLevel();
				if (level == null) continue;
				int ord = SeedSplit.Instance.OrdinalOf(level);
				if (ord < 0) continue;
				int diff = Math.Abs(ord - ordinal);
				if (diff < bestDiff) {
					best = info;
					bestDiff = diff;
				}
			}
			if (best != null) return best;
		}
		var mid = MassSync.Instance._midPos;
		return WorldLoader.GetClosestLevelToPosition(mid);
	}

	private static int OrdinalAt(Vector3 position) {
		var info = WorldLoader.GetClosestLevelToPosition(position);
		var level = info?.GetLevel();
		return level != null ? SeedSplit.Instance.OrdinalOf(level) : -1;
	}

	private static int LocalOrdinal() {
		if (!WorldLoader.initialized || WorldLoader.instance == null) return -1;
		var level = WorldLoader.GetCurrentLevelFromBounds()?.GetLevel();
		if (level != null) {
			int ord = SeedSplit.Instance.OrdinalOf(level);
			if (ord >= 0) return ord;
		}
		var player = ENT_Player.GetPlayer();
		return player != null ? OrdinalAt(player.transform.position) : -1;
	}

	/// <summary>Effective team value of a mass buff: sum over living players / (N / 2).</summary>
	public float EffectiveBuff(string id, float localValue) {
		if (id != "massResist" && id != "massSpeedMult" && id != "massSlow") return localValue;
		var local = ENT_Player.GetPlayer();
		float sum = local != null && !local.IsDead() ? localValue : 0f;
		foreach (var kvp in _progress) {
			if (Time.unscaledTime - kvp.Value.Time > PROGRESS_STALE) continue;
			if (!RPManager.Instance.Players.TryGetValue(kvp.Key, out var container)
				|| container == null || container.IsDead) continue;
			sum += id switch {
				"massResist" => kvp.Value.Resist,
				"massSpeedMult" => kvp.Value.SpeedMult,
				_ => kvp.Value.Slow,
			};
		}
		return _memberCount <= 1 ? sum : sum * 2f / _memberCount;
	}

	#endregion

	#region[Client mirror]

	/// <summary>Applies the shared state to the client floor and freezes its local movement for this Update.</summary>
	public bool BeginClient(DEN_DeathFloor floor, out float savedSpeed) {
		savedSpeed = floor.speed;
		if (!_hasState) return false;
		try {
			ApplyState(floor);
			floor.speed = 0f;
			// the host owns the wake state; force it true for this frame so a lagging state packet cannot
			// replay the wake roar every frame (the real value is restored by ApplyState in EndClient)
			HasStartedRef(floor) = true;
			return true;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] client frame: {ex}");
			return false;
		}
	}

	/// <summary>Restores client floor fields after the mirrored Update.</summary>
	public void EndClient(DEN_DeathFloor floor, float savedSpeed) {
		try {
			floor.speed = savedSpeed;
			if (_hasState) ApplyState(floor);
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] end client frame: {ex}");
		}
	}

	public void ApplyState(DEN_DeathFloor floor) {
		var p = floor.transform.position;
		p.y = _state.Y;
		floor.transform.position = p;
		floor.speed = _state.Speed;
		SpeedMultRef(floor) = _state.SpeedMult;
		ActiveRef(floor) = _state.Active;
		HasStartedRef(floor) = _state.Started;
	}

	#endregion

	#region[Reflection]

	private static readonly AccessTools.FieldRef<DEN_DeathFloor, float> SpeedMultRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, float>("speedMult");
	private static readonly AccessTools.FieldRef<DEN_DeathFloor, bool> ActiveRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, bool>("active");
	private static readonly AccessTools.FieldRef<DEN_DeathFloor, bool> HasStartedRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, bool>("hasStarted");
	private static readonly AccessTools.FieldRef<DEN_DeathFloor, bool> RubberbandActiveRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, bool>("rubberbandActive");
	private static readonly AccessTools.FieldRef<DEN_DeathFloor, float> PlayerDistanceRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, float>("playerDistance");

	#endregion
}

#region[Patches]

[HarmonyPatch(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.Update))]
public static class Patch_MassSync_Update {
	private static bool Prefix(DEN_DeathFloor __instance, ref MassSync.HostFrame __state) {
		try {
			if (!MassSync.Active || DEN_DeathFloor.instance != __instance) return true;
			if (MPSteamworks.IsHost) {
				__state = MassSync.Instance.BeginHost(__instance);
				return true;
			}
			if (MassSync.Instance.BeginClient(__instance, out float speed)) {
				__state.Client = true;
				__state.Speed0 = speed;
				return true;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] Update prefix: {ex}");
			MassSync.InMassUpdate = false;
		}
		return true;
	}

	private static void Postfix(DEN_DeathFloor __instance, MassSync.HostFrame __state) {
		try {
			if (!MassSync.Active || DEN_DeathFloor.instance != __instance) return;
			if (MPSteamworks.IsHost) {
				MassSync.Instance.EndHost(__instance, __state);
			} else if (__state.Client) {
				MassSync.Instance.EndClient(__instance, __state.Speed0);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] Update postfix: {ex}");
		}
	}

	private static Exception? Finalizer(Exception? __exception, DEN_DeathFloor __instance, MassSync.HostFrame __state) {
		try {
			if (MPSteamworks.IsHost) MassSync.Instance.EndHostCleanup(__instance, __state);
			else MassSync.InMassUpdate = false;
		} catch { /* keep the original exception */ }
		return __exception;
	}
}

// Team travel distance: the fastest living player. EndHostCleanup-shifted playerEaseHeight turns the growth
// threshold into the team average; the wake check keeps using playerStartHeight (first player wakes the mass).
[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.GetPlayerTravelDistance))]
public static class Patch_MassSync_TravelDistance {
	private static bool Prefix(ref float __result) {
		if (!MassSync.InMassUpdate) return true;
		__result = MassSync.Instance.TeamTravelMax;
		return false;
	}
}

// Tile multiplier comes from the tile midway between the slowest and fastest living player.
[HarmonyPatch(typeof(WorldLoader), nameof(WorldLoader.GetCurrentLevel))]
public static class Patch_MassSync_CurrentLevel {
	private static bool Prefix(ref LevelInfo __result) {
		if (!MassSync.InMassUpdate) return true;
		var level = MassSync.Instance.TeamLevel;
		if (level == null) return true;
		__result = level;
		return false;
	}
}

// Mass buffs apply to the whole team: sum over living players / (N / 2).
[HarmonyPatch(typeof(GameEntity.EntityBuff), nameof(GameEntity.EntityBuff.GetBuff), new[] { typeof(string) })]
public static class Patch_MassSync_Buffs {
	private static void Postfix(string id, ref float __result) {
		if (!MassSync.InMassUpdate) return;
		__result = MassSync.Instance.EffectiveBuff(id, __result);
	}
}

// Shared mode: restoring a disk save must not move the shared mass.
[HarmonyPatch(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.LoadDataFromSave))]
public static class Patch_MassSync_LoadDataFromSave {
	private static bool Prefix(DEN_DeathFloor __instance) {
		try {
			if (!MassSync.Active || !MassSync.Instance.HasState) return true;
			MassSync.Instance.ApplyState(__instance);
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] LoadDataFromSave: {ex}");
			return true;
		}
	}
}

// A client's local mass changes are dropped in shared mode; they will be forwarded to the host by the mass-events step.
[HarmonyPatch]
public static class Patch_MassSync_ClientMutators {
	private static IEnumerable<System.Reflection.MethodBase> TargetMethods() {
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetSpeed), new[] { typeof(float) });
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.AdjustSpeed));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetSpeedMultiplier));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetSpeedIncreaseMultiplier));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetRubberbandActive));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetActive));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetHeight), new[] { typeof(float) });
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetHeightRelativeToTransform));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.MoveToHeightOfTransform));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.RaiseOverTime));
		yield return AccessTools.Method(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.SetUpdateSpeedMultiplier));
	}

	private static bool Prefix() => !(MassSync.Active && !MPSteamworks.IsHost);
}

#endregion
