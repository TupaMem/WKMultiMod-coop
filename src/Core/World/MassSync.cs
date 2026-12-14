using HarmonyLib;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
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
/// The mass owner owns the shared state: absolute height, <c>speed</c>, <c>speedMult</c>, <c>active</c>,
/// <c>hasStarted</c>. It is the host; when the host is on a campaign shortcut, the host delegates ownership to a
/// client that is still on the main route. The owner still runs the game's own <see cref="DEN_DeathFloor.Update"/>
/// on its local floor, but with team inputs patched in: travel distance = the fastest living player (mass wakes on
/// the first player), speed growth threshold = the team average, tile multiplier = the tile midway between the
/// slowest and fastest living player, rubberband distance = distance to the middle player instead of its own.
/// The result is copied into the state and broadcast.
/// </para>
/// <para>
/// Non-owners mirror the received state into their own <see cref="DEN_DeathFloor"/> and do not simulate it locally.
/// Scripted <see cref="UT_GooController"/> events are forwarded to the owner; automatic trigger-zone events are
/// applied once (the first player wins), and automatic raises wait until no living player is below the target height.
/// A player on a shortcut runs its own local mass and is left out of the team mass while it is in a separate frame.
/// A player locked under a closed SiloDoor runs a local phantom mass at the shared coordinates (it still counts in
/// the team formula until death, but never owns or broadcasts the shared mass).
/// A client that receives nothing for <see cref="CLIENT_TIMEOUT"/> seconds falls back to the vanilla local simulation
/// (no lobby-host migration yet).
/// </para>
/// </summary>
public class MassSync : Singleton<MassSync>, ISyncModule {
	#region[Data]

	public const string LOBBY_FLAG = "mass sync";

	private const float STATE_HZ = 20f;
	private const float PROGRESS_HZ = 2f;
	private const float CLIENT_TIMEOUT = 3f;
	private const float PROGRESS_STALE = 10f;

	private const byte KIND_STATE = 0;     // owner -> everyone
	private const byte KIND_PROGRESS = 1;  // player -> everyone
	private const byte KIND_EVENT = 2;     // player -> owner
	private const byte KIND_OWNER = 3;     // host -> everyone
	public const byte KIND_DOOR_CROSS = 4; // client -> host: the local player passed a SiloDoor
	public const byte KIND_DOOR_CLOSE = 5; // host -> everyone: close that SiloDoor

	private const byte FLAG_ACTIVE = 1 << 0;
	private const byte FLAG_STARTED = 1 << 1;

	// Event origin: deliberate actions apply immediately and are never deduplicated; automatic trigger sources are
	// applied once (the first player wins), and zone-entry raises additionally wait for the team.
	private const byte SOURCE_DELIBERATE = 0;
	private const byte SOURCE_ZONE = 1;          // runOnce trigger zone: applied once (first player)
	private const byte SOURCE_MASS_TRIGGER = 2;
	private const byte SOURCE_ZONE_REPEAT = 3;   // reusable trigger zone: applied on every entry, like vanilla
	private const byte SOURCE_ZONE_TEAM = 4;     // reusable zone SetSpeedMult: applied by the team occupancy rule
	private const byte SOURCE_TIMER = 5;         // UT_Timer event: automatic, started on every client

	private const byte EV_RESET = 0;
	private const byte EV_SPEED = 1;
	private const byte EV_ADJUST_SPEED = 2;
	private const byte EV_SPEED_MULT = 3;
	private const byte EV_SPEED_INCREASE_MULT = 4;
	private const byte EV_RUBBERBAND = 5;
	private const byte EV_ACTIVE = 6;
	private const byte EV_SET_HEIGHT = 7;
	private const byte EV_HEIGHT_RELATIVE = 8;
	private const byte EV_HEIGHT_RELATIVE_IF_ABOVE = 9;
	private const byte EV_MOVE_HEIGHT = 10;
	private const byte EV_MOVE_HEIGHT_IF_ABOVE = 11;
	private const byte EV_RAISE_OVER_TIME = 12;
	private const byte EV_OBJECT_ACTIVE = 13;
	// state height of a mass whose owner has its mass object switched off
	private const float GONE_Y = -100000f;

	/// <summary>Progress packet flag: this player is on a shortcut branch in a separate coordinate frame.</summary>
	private const byte PROGRESS_SEPARATE = 1 << 0;

	/// <summary>Progress packet flag: this player currently runs a locked-out phantom mass at the shared coordinates.</summary>
	private const byte PROGRESS_PHANTOM = 1 << 1;

	/// <summary>Progress packet flag: this player is inside a rest chamber (the world and its mass are hidden).</summary>
	private const byte PROGRESS_CHAMBER = 1 << 2;

	private const float RAISE_MARGIN = 2f;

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
		public bool Separate;
		public bool Phantom;
		public bool Chamber;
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

	/// <summary>Set by the door module while this player runs a locked-out phantom mass at the shared coordinates.</summary>
	public static bool PhantomOwnership { get; set; }

	/// <summary>Set by the chamber patches while the local player is inside a rest chamber (the world is hidden).</summary>
	public static bool InChamber { get; set; }

	/// <summary>
	/// The local player cannot simulate the shared mass: hidden rest chamber, paused (vanilla Update stops),
	/// disk revive in progress (slowed time scale), or the run has ended for it (score screen).
	/// </summary>
	public static bool Unavailable {
		get {
			if (InChamber) return true;
			try {
				var gm = CL_GameManager.gMan;
				if (gm == null || CL_GameManager.runHasEnded) return true;
				return gm.isPaused || gm.IsReviving() || Time.timeScale < 0.99f;
			} catch {
				return false;
			}
		}
	}

	/// <summary>Shared mass mirrors/authority is in effect for the local player.</summary>
	public static bool Active => SharedMode && !LocalOwnership && !PhantomOwnership;

	/// <summary>The local player currently simulates the shared mass and broadcasts it.</summary>
	public static bool IsOwner => Active && !Unavailable && Instance._ownerId == MPSteamworks.UserSteamId;

	/// <summary>A non-owner currently mirrors the owner's state (as opposed to the timeout fallback).</summary>
	public static bool Mirroring => Active && !IsOwner && Instance._hasState;

	/// <summary>True while DEN_DeathFloor.Update runs with team inputs patched in.</summary>
	public static bool InMassUpdate { get; internal set; }

	public static bool InZoneTrigger => _zoneDepth > 0;

	/// <summary>A trigger zone is firing because a remote player's model touched it on this machine.</summary>
	public static bool InRemoteModelZone => _zoneDepth > 0 && _zoneRemoteModel;

	// the zone currently firing on this machine
	private static UT_TriggerZone? _zone;
	private static bool _zoneEnter;
	private static bool _zoneRemoteModel;
	public static bool InMassTrigger => _massTriggerDepth > 0;

	// the UT_Timer currently firing its events on this machine
	private static UT_Timer? _timer;
	private static int _timerDepth;

	public static void PushTimer(UT_Timer timer) {
		_timerDepth++;
		_timer = timer;
	}

	public static void PopTimer() {
		_timerDepth = Math.Max(0, _timerDepth - 1);
		if (_timerDepth == 0) _timer = null;
	}

	private static int _zoneDepth;
	private static int _massTriggerDepth;

	public static void PushZoneTrigger(UT_TriggerZone zone, Collider other, bool enter) {
		_zoneDepth++;
		_zone = zone;
		_zoneEnter = enter;
		// a remote player's model touching this client's zone must not fire goo events here
		_zoneRemoteModel = other != null && other.GetComponentInParent<WKMPMod.Components.RemotePlayer>() != null;
	}
	public static void PopZoneTrigger() {
		_zoneDepth = Math.Max(0, _zoneDepth - 1);
		if (_zoneDepth == 0) _zone = null;
	}

	public static void PushMassTrigger() => _massTriggerDepth++;
	public static void PopMassTrigger() => _massTriggerDepth = Math.Max(0, _massTriggerDepth - 1);

	public bool HasState => _hasState;

	/// <summary>Current shared mass height, if any state is known (owner or mirror).</summary>
	public static bool TryGetSharedY(out float y) {
		y = 0f;
		try {
			if (!Instance._hasState) return false;
			y = Instance._state.Y;
			return true;
		} catch {
			return false;
		}
	}
	public LevelInfo? TeamLevel => _teamLevel;
	public float TeamTravelMax => _teamTravelMax;

	public string ModuleName => "MassSync";
	public bool IsEnabled { get; set; } = true;

	private State _state;
	private bool _hasState;
	// client: mass vertical velocity estimated from the last two states, for extrapolation between packets
	private float _velocity;
	private const float MAX_EXTRAPOLATION = 0.25f;
	private ushort _seq;
	private float _lastStateTime;
	// who simulates the shared mass: the host, or a main-route client while the host is on a shortcut
	private IDType _ownerId;

	private readonly TickTimer _stateTick = new TickTimer(1f / STATE_HZ, true, staggered: true);
	private readonly TickTimer _progressTick = new TickTimer(1f / PROGRESS_HZ, true, staggered: true);
	private readonly TickTimer _flagTick = new TickTimer(1f, true, staggered: true);

	private readonly Dictionary<IDType, Progress> _progress = new();
	private readonly HashSet<ulong> _seenEvents = new();

	// automatic raise waiting for the last living player below the target
	private float? _pendingRaise;

	// team metrics for the current owner frame
	private int _memberCount = 1;
	private float _teamTravelMax;
	private float _teamTravelAvg;
	private float _teamMinY = float.PositiveInfinity;
	private float _midY;
	private Vector3 _midPos;
	private LevelInfo? _teamLevel;

	private MassSync() {
		EventBusNet.OnLobbyEntered += _ => PublishFlag();
		EventBusNet.OnLobbyHostChanged += OnLobbyHostChanged;
	}

	private static void PublishFlag() {
		if (MPSteamworks.IsHost) MPSteamworks.Instance.SetLobbyData(LOBBY_FLAG, "1");
	}

	/// <summary>After host migration the new host owns (or delegates) the shared mass.</summary>
	private void OnLobbyHostChanged(Friend oldHost, bool isHost) {
		if (!isHost) return;
		try {
			if (LocalOwnership || PhantomOwnership || Unavailable) {
				IDType next = PickDelegate();
				if (next != 0) AssignOwner(next);
				else {
					_ownerId = MPSteamworks.UserSteamId;
					_seq = 0;
				}
			} else {
				AssignOwner(MPSteamworks.UserSteamId);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] host migration: {ex}");
		}
	}

	#endregion

	#region[Module lifecycle]

	public void ReadyUpdate(float deltaTime) {
		// a campaign shortcut player runs their own local mass until the world merges back into the main route
		bool separate = SharedMode && ShortcutMergeModule.ModeOn && ShortcutMergeModule.InSeparateFrame;
		if (separate != LocalOwnership) MPMain.LogInfo($"[MassSync] local separate frame: {separate} ({ShortcutMergeModule.DescribeCurrent()})");
		LocalOwnership = separate;
		if (!SharedMode) {
			PhantomOwnership = false;
			return;
		}
		if (_ownerId == 0 || !MPSteamworks.Instance.MemberIDs.Contains(_ownerId)) {
			_ownerId = MPSteamworks.Instance.HostSteamId;
			_seq = 0;
		}
		if (!MPSteamworks.IsHost || !_flagTick.TryTick()) return;
		// safety net: the flag may not be in the lobby data if the lobby was created by a build without it
		if (MPSteamworks.Instance.LobbyData?.ContainsKey(LOBBY_FLAG) != true) PublishFlag();
		UpdateOwnership();
	}

	/// <summary>
	/// Host only: hands the shared mass to a main-route client while the host is on a shortcut, and takes it back
	/// once the host is back on the main route. Runs once a second; assignments are reliable packets.
	/// </summary>
	private void UpdateOwnership() {
		if (LocalOwnership || PhantomOwnership || Unavailable) {
			// the host runs its own shortcut/phantom state or cannot simulate; another main-route player keeps the mass going
			bool ownerOk = _ownerId != MPSteamworks.UserSteamId
				&& !IsSeparate(_ownerId) && !IsPhantom(_ownerId) && !IsChamber(_ownerId);
			if (ownerOk) {
				// repeat the assignment so peers that joined after it also know the owner
				BroadcastOwner(_ownerId);
				return;
			}
			IDType next = PickDelegate();
			if (next != 0) {
				AssignOwner(next);
			} else if (_ownerId != MPSteamworks.UserSteamId) {
				// nobody is on the main route: keep the state, but do not broadcast a local mass as shared
				_ownerId = MPSteamworks.UserSteamId;
				_seq = 0;
				MPMain.LogInfo("[MassSync] no main-route client to own the shared mass");
			}
			return;
		}
		if (_ownerId != MPSteamworks.UserSteamId) AssignOwner(MPSteamworks.UserSteamId);
	}

	/// <summary>Lowest-id player on the main route with a fresh progress report, no phantom mass and not in a chamber.</summary>
	private IDType PickDelegate() {
		IDType best = 0;
		foreach (var id in MPSteamworks.Instance.MemberIDs) {
			if (id == MPSteamworks.UserSteamId) continue;
			if (!_progress.TryGetValue(id, out var report) || Time.unscaledTime - report.Time > PROGRESS_STALE) continue;
			if (report.Separate || report.Phantom || report.Chamber) continue;
			if (GhostSync.IsOutOfRun(id)) continue;
			if (best == 0 || id < best) best = id;
		}
		return best;
	}

	private void AssignOwner(IDType owner) {
		if (owner == _ownerId) return;
		_ownerId = owner;
		_seq = 0;
		MPMain.LogInfo($"[MassSync] mass owner -> {owner}");
		BroadcastOwner(owner);
	}

	private void BroadcastOwner(IDType owner) {
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_OWNER);
		writer.Put(owner);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	public void SyncUpdate(float deltaTime) {
		if (!SharedMode) {
			ClearState();
			return;
		}
		// shortcut/local ownership: this player's mass is separate, so neither mirror nor broadcast it.
		// The progress heartbeat still goes out, so the owner and the host know to leave this player out.
		if (IsOwner) {
			if (_hasState && _stateTick.TryTick()) {
				// a switched-off mass object stops its Update, so the state would keep its last height for the mirrors
				var floor = DEN_DeathFloor.instance;
				if (floor != null && !floor.gameObject.activeInHierarchy) {
					_state = new State(GONE_Y, _state.Speed, _state.SpeedMult, false, _state.Started);
				}
				BroadcastState();
			}
			return;
		}
		if (Active && _hasState && Time.unscaledTime - _lastStateTime > CLIENT_TIMEOUT) {
			_hasState = false;
			MPMain.LogWarning("[MassSync] mass state timed out, local simulation restored");
		}
		if (_progressTick.TryTick()) SendProgress();
	}

	public void OnResetMap() {
		// The shared mass survives the host's own level loads: keep _state/_hasState and only drop transient data.
		_progress.Clear();
		_seenEvents.Clear();
		ButtonSync.Clear();
		_teamZones.Clear();
		_timerSeen.Clear();
		_pendingRaise = null;
		_teamLevel = null;
		InChamber = false;
	}

	public void OnLeave() {
		OnResetMap();
		ClearState();
		_seq = 0;
		_ownerId = 0;
		LocalOwnership = false;
		PhantomOwnership = false;
	}

	public void OnEnd() => OnLeave();

	private void ClearState() {
		_hasState = false;
		_velocity = 0f;
		_teamLevel = null;
	}

	#endregion

	#region[Network]

	public void HandlePacket(IDType senderId, DataReader reader) {
		try {
			byte kind = reader.GetByte();
			// one channel (WorldStateSync) for every co-op module; route each kind explicitly
			switch (kind) {
				case GhostSync.KIND_DEATH:
				case GhostSync.KIND_STATE:
				case GhostSync.KIND_REVIVE_REQ:
				case GhostSync.KIND_REVIVE:
				case GhostSync.KIND_LATE_JOIN:
					GhostSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case WalletSync.KIND_DELTA:
				case WalletSync.KIND_STATE:
				case WalletSync.KIND_UPGRADES:
				case WalletSync.KIND_UPGRADE:
					WalletSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case SeedSplit.KIND_VENDOR_BREAK:
					SeedSplit.HandleVendorPacket(reader);
					return;
				case SeedSplit.KIND_ROACH_KILL:
					SeedSplit.HandleRoachKill(reader);
					return;
				case ButtonSync.KIND_PRESS:
				case ButtonSync.KIND_HOLD_DONE:
					ButtonSync.Handle(kind, reader);
					return;
				case PropSync.KIND_POSE:
				case PropSync.KIND_CLAIM:
					PropSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case BreakSync.KIND_BREAK:
					BreakSync.Handle(reader);
					return;
				case BreakSync.KIND_SCAFFOLD:
					BreakSync.HandleScaffold(reader);
					return;
				case CallSync.KIND_CALL:
					CallSync.Handle(reader);
					return;
				case DeviceSync.KIND_DOOR:
				case DeviceSync.KIND_TOGGLE:
				case DeviceSync.KIND_LEVER:
				case DeviceSync.KIND_COUNTER:
				case DeviceSync.KIND_SNAPSHOT_REQ:
				case DeviceSync.KIND_SNAPSHOT:
					DeviceSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case TimerSync.KIND_TIMER:
					TimerSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case SequenceSync.KIND_SEQUENCE:
					SequenceSync.HandlePacket(reader);
					return;
				case DenizenVisualSync.KIND_BARNACLE:
				case DenizenVisualSync.KIND_BARNACLE_VOMIT:
				case DenizenVisualSync.KIND_TURRET_AIM:
				case DenizenVisualSync.KIND_TURRET_SHOT:
				case DenizenVisualSync.KIND_BARNACLE_GRAB:
				case DenizenVisualSync.KIND_BARNACLE_RELEASE:
					DenizenVisualSync.Instance.HandlePacket(senderId, kind, reader);
					return;
				case GhostDroneSync.KIND_GHOST_POSE:
					GhostDroneSync.Instance.HandlePacket(senderId, reader);
					break;
				case BodySizeSync.KIND_BODY_SIZE:
					BodySizeSync.Instance.HandlePacket(senderId, reader);
					return;
				case KIND_STATE:
				case KIND_PROGRESS:
				case KIND_EVENT:
				case KIND_OWNER:
				case KIND_DOOR_CROSS:
				case KIND_DOOR_CLOSE:
					break;
				default:
					MPMain.LogWarning($"[MassSync] unknown WorldStateSync kind {kind}");
					return;
			}
			if (kind == KIND_STATE) {
				IDType owner = _ownerId != 0 ? _ownerId : MPSteamworks.Instance.HostSteamId;
				if (senderId != owner) return;
				ushort seq = reader.GetUShort();
				if (_hasState && (short)(seq - _seq) <= 0) return;
				float y = reader.GetFloat();
				float speed = reader.GetFloat();
				float speedMult = reader.GetFloat();
				byte flags = reader.GetByte();
				_seq = seq;
				if (_hasState) {
					float dt = Time.unscaledTime - _lastStateTime;
					float dy = y - _state.Y;
					// a jump (height event, teleport) is not motion: do not extrapolate it
					_velocity = dt > 0.001f && Mathf.Abs(dy) < 5f ? Mathf.Clamp(dy / dt, -20f, 20f) : 0f;
				}
				_state = new State(y, speed, speedMult,
					(flags & FLAG_ACTIVE) != 0, (flags & FLAG_STARTED) != 0);
				_hasState = true;
				_lastStateTime = Time.unscaledTime;
				return;
			}
			if (kind == KIND_PROGRESS) {
				if (senderId == MPSteamworks.UserSteamId) return;
				// same order as SendProgress: the flags byte is written last
				int ordinal = reader.GetInt();
				float travel = reader.GetFloat();
				float resist = reader.GetFloat();
				float speedMult = reader.GetFloat();
				float slow = reader.GetFloat();
				byte flags = reader.GetByte();
				_progress[senderId] = new Progress {
					Ordinal = ordinal,
					Travel = travel,
					Resist = resist,
					SpeedMult = speedMult,
					Slow = slow,
					Separate = (flags & PROGRESS_SEPARATE) != 0,
					Phantom = (flags & PROGRESS_PHANTOM) != 0,
					Chamber = (flags & PROGRESS_CHAMBER) != 0,
					Time = Time.unscaledTime,
				};
				return;
			}
			if (kind == KIND_EVENT) {
				if (!IsOwner || senderId == MPSteamworks.UserSteamId) return;
				ulong key = reader.GetULong();
				byte source = reader.GetByte();
				byte ev = reader.GetByte();
				float value = reader.GetFloat();
				bool enter = reader.GetBool();
				float timerWindow = reader.GetFloat();
				if (source == SOURCE_TIMER) {
					if (TryMarkSeenTimer(key, timerWindow)) ApplyEvent(SOURCE_DELIBERATE, ev, value);
					return;
				}
				if (source == SOURCE_ZONE_TEAM) {
					UpdateTeamZone(senderId, key, enter, value);
					return;
				}
				if (source == SOURCE_ZONE_REPEAT) {
					// reusable zones fire for every player, as in vanilla; raises still wait for the team
					ApplyEvent(SOURCE_ZONE, ev, value);
					return;
				}
				if (source != SOURCE_DELIBERATE && !TryMarkSeen(key)) return;
				ApplyEvent(source, ev, value);
				return;
			}
			if (kind == KIND_OWNER) {
				if (senderId != MPSteamworks.Instance.HostSteamId) return;
				IDType next = reader.GetULong();
				if (next == _ownerId) return;
				_ownerId = next;
				_seq = 0;
				_lastStateTime = Time.unscaledTime;
				MPMain.LogInfo($"[MassSync] mass owner -> {next}");
				return;
			}
			if (kind == KIND_DOOR_CROSS) {
				if (!MPSteamworks.IsHost) return;
				ulong doorKey = reader.GetULong();
				float doorY = reader.GetFloat();
				SiloDoorSync.Instance.HandleCross(senderId, doorKey, doorY, reader.GetInt());
				return;
			}
			if (kind == KIND_DOOR_CLOSE) {
				if (senderId != MPSteamworks.Instance.HostSteamId) return;
				SiloDoorSync.Instance.HandleClose(reader.GetULong());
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
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_PROGRESS);
		writer.Put(LocalOrdinal());
		writer.Put(CL_GameManager.GetPlayerTravelDistance());
		writer.Put(GetBuff(player, "massResist"));
		writer.Put(GetBuff(player, "massSpeedMult"));
		writer.Put(GetBuff(player, "massSlow"));
		byte flags = 0;
		if (LocalOwnership) flags |= PROGRESS_SEPARATE;
		if (PhantomOwnership) flags |= PROGRESS_PHANTOM;
		if (Unavailable) flags |= PROGRESS_CHAMBER;
		writer.Put(flags);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	private static float GetBuff(ENT_Player? player, string id) {
		try {
			return player != null ? player.curBuffs.GetBuff(id) : 0f;
		} catch {
			return 0f;
		}
	}

	#endregion

	#region[Mass events]

	/// <summary>
	/// Called by the UT_GooController patch. Returns true to let the vanilla method run, false to block it.
	/// A non-owner always forwards the event to the mass owner (its own mass is a mirror); the owner applies
	/// scripted events locally and deduplicates automatic sources. Automatic height raises are applied through
	/// the waiting rule.
	/// </summary>
	public bool BeforeControllerEvent(UT_GooController controller, MethodBase method, object[] args) {
		if (!Active) return true;
		if (InRemoteModelZone) return false;
		// a replayed button press: the presser already forwarded this event
		if (ButtonSync.Applying) return false;
		byte source = SOURCE_DELIBERATE;
		ulong zoneKey = 0;
		if (InZoneTrigger && _zone != null) {
			source = _zone.runOnce ? SOURCE_ZONE : SOURCE_ZONE_REPEAT;
			zoneKey = MPUtil.Hash64(MPUtil.BuildFullPath(_zone.transform));
		} else if (InMassTrigger) {
			source = SOURCE_MASS_TRIGGER;
		} else if (_timerDepth > 0 && _timer != null) {
			// a timer runs on every client that started it; its events are automatic, not a player action
			source = SOURCE_TIMER;
		}
		string name = method.Name;

		byte ev;
		float value;
		ulong key;
		bool height = false;

		switch (name) {
			case nameof(UT_GooController.ResetAffectors):
				ev = EV_RESET; value = 0f; key = EventKey(controller, name);
				break;
			case nameof(UT_GooController.SetSpeed):
				ev = EV_SPEED; value = (float)args[0]; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.AdjustSpeed):
				ev = EV_ADJUST_SPEED; value = (float)args[0]; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.SetSpeedMult):
				ev = EV_SPEED_MULT; value = (float)args[0]; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.SetSpeedIncreaseMultiplier):
				ev = EV_SPEED_INCREASE_MULT; value = (float)args[0]; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.SetRubberbandActive):
				ev = EV_RUBBERBAND; value = (bool)args[0] ? 1f : 0f; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.SetActive):
				ev = EV_ACTIVE; value = (bool)args[0] ? 1f : 0f; key = EventKey(controller, name, value);
				break;
			case nameof(UT_GooController.SetHeight):
				ev = EV_SET_HEIGHT; value = (float)args[0]; key = EventKey(controller, name, value); height = true;
				break;
			case nameof(UT_GooController.SetHeightRelativeToController):
				ev = EV_HEIGHT_RELATIVE;
				value = controller.transform.position.y + (float)args[0];
				key = EventKey(controller, name, (float)args[0]);
				height = true;
				break;
			case nameof(UT_GooController.SetHeightRelativeToControllerIfAbove):
				ev = EV_HEIGHT_RELATIVE_IF_ABOVE;
				value = controller.transform.position.y + (float)args[0];
				key = EventKey(controller, name, (float)args[0]);
				height = true;
				break;
			case nameof(UT_GooController.MoveToTransformHeight): {
				ev = EV_MOVE_HEIGHT;
				var target = args[0] as Transform;
				value = target != null ? target.position.y : controller.transform.position.y;
				key = EventKey(controller, name) ^ MPUtil.Hash64(MPUtil.BuildFullPath(target));
				height = true;
				break;
			}
			case nameof(UT_GooController.SlowMoveToTransformHeightIfAbove):
				ev = EV_MOVE_HEIGHT_IF_ABOVE;
				value = controller.transform.position.y;
				key = EventKey(controller, name);
				height = true;
				break;
			case nameof(UT_GooController.RaiseOverTime):
				ev = EV_RAISE_OVER_TIME;
				value = (float)args[0] * controller.raiseOverTimeMultiplier;
				key = EventKey(controller, name, (float)args[0]);
				height = true;
				break;
			case nameof(UT_GooController.SetGooObjectActive):
				// a chamber portal hides the mass for its own player only; any other switch (a transition's stopper or
				// starter) is the team's
				if (controller.GetComponent<UT_ChamberLoader>() != null) return true;
				ev = EV_OBJECT_ACTIVE; value = (bool)args[0] ? 1f : 0f; key = EventKey(controller, name, value);
				break;
			default:
				return true;
		}
		if (ev == EV_OBJECT_ACTIVE) {
			// the local mass object follows the switch as in vanilla; the owner's follows through the event
			if (!IsOwner && Mirroring) SendEvent(key, SOURCE_DELIBERATE, ev, value, false, -1f);
			return true;
		}
		if (source == SOURCE_ZONE_REPEAT && ev == EV_SPEED_MULT) {
			source = SOURCE_ZONE_TEAM;
			key = zoneKey;
		}
		bool enter = _zoneEnter;
		float timerWindow = -1f;

		if (source == SOURCE_TIMER) {
			// a repeating timer may legitimately fire again after its period; a one-shot timer fires once per run
			timerWindow = _timer != null && _timer.repeat ? Mathf.Max(0.5f, _timer.time * 0.5f) : -1f;
		}

		if (IsOwner) {
			if (source == SOURCE_TIMER) {
				if (TryMarkSeenTimer(key, timerWindow)) ApplyEvent(SOURCE_DELIBERATE, ev, value);
				return false;
			}
			if (source == SOURCE_ZONE_TEAM) {
				UpdateTeamZone(MPSteamworks.UserSteamId, key, enter, value);
				return false;
			}
			if (source == SOURCE_ZONE_REPEAT) {
				ApplyEvent(SOURCE_ZONE, ev, value);
				return false;
			}
			if (source == SOURCE_DELIBERATE) {
				// a deliberate height change (or a reset) supersedes any scripted raise that is still waiting
				if (height || ev == EV_RESET) _pendingRaise = null;
				return true;
			}
			if (!TryMarkSeen(key)) return false;
			// All automatic events go through the same path for owner and clients, so a reset also cancels a
			// waiting raise and the "once" rule is enforced in one place.
			ApplyEvent(source, ev, value);
			return false;
		}

		// not mirroring: this player timed out or was never in shared mode, so let its own scripted events run
		if (!Mirroring) return true;
		SendEvent(key, source, ev, value, enter, timerWindow);
		return false;
	}

	private void SendEvent(ulong key, byte source, byte ev, float value, bool enter, float timerWindow) {
		IDType owner = _ownerId != 0 ? _ownerId : MPSteamworks.Instance.HostSteamId;
		if (owner == MPSteamworks.UserSteamId) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, owner, PacketType.WorldStateSync);
		writer.Put(KIND_EVENT);
		writer.Put(key);
		writer.Put(source);
		writer.Put(ev);
		writer.Put(value);
		writer.Put(enter);
		writer.Put(timerWindow);
		SteamId ownerId = owner;
		MPSteamworks.Instance.SendToPeer(ownerId, writer, SendType.Reliable);
	}

	/// <summary>Applies an event from another player (or from a local automatic trigger).</summary>
	public void ApplyEvent(byte source, byte ev, float value) {
		try {
			var floor = DEN_DeathFloor.instance;
			if (floor == null) return;
			if (ev == EV_OBJECT_ACTIVE) {
				floor.gameObject.SetActive(value != 0f);
				return;
			}
			if (ev == EV_RESET) {
				_pendingRaise = null;
				floor.StopAllCoroutines();
				return;
			}
			if (ev >= EV_SET_HEIGHT && ev <= EV_MOVE_HEIGHT_IF_ABOVE) {
				ApplyHeight(ev, value, source == SOURCE_ZONE);
				return;
			}
			if (ev == EV_RAISE_OVER_TIME) {
				StartRaise(floor, value);
				return;
			}
			switch (ev) {
				case EV_SPEED:
					floor.speed = value;
					break;
				case EV_ADJUST_SPEED:
					floor.speed = Mathf.Max(0f, floor.speed + value);
					break;
				case EV_SPEED_MULT:
					SpeedMultRef(floor) = value;
					break;
				case EV_SPEED_INCREASE_MULT:
					SpeedIncreaseRateMultiplierRef(floor) = value;
					break;
				case EV_RUBBERBAND:
					RubberbandActiveRef(floor) = value != 0f;
					break;
				case EV_ACTIVE:
					ActiveRef(floor) = value != 0f;
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] event {ev}: {ex}");
		}
	}

	private void ApplyHeight(byte ev, float target, bool fromZone) {
		var floor = DEN_DeathFloor.instance;
		if (floor == null) return;
		float y = floor.transform.position.y;

		if (ev == EV_HEIGHT_RELATIVE_IF_ABOVE || ev == EV_MOVE_HEIGHT_IF_ABOVE) {
			if (y <= target) return;
			// automatic zone lowering is instant; deliberate actions keep the vanilla slow move
			if (fromZone || ev == EV_HEIGHT_RELATIVE_IF_ABOVE) SetFloorY(floor, target);
			else StartMove(floor, target);
			return;
		}

		// deliberate actions keep vanilla semantics: SetHeight is instant, MoveToHeight is a fast lerp
		if (!fromZone) {
			_pendingRaise = null;
			if (ev == EV_MOVE_HEIGHT) StartMove(floor, target);
			else if (ev == EV_SET_HEIGHT) floor.SetHeight(target);
			else SetFloorY(floor, target);
			return;
		}

		if (target <= y + 0.01f) {
			_pendingRaise = null;
			SetFloorY(floor, target);
			return;
		}
		// wait for the last living player below the target, then raise fast
		_pendingRaise = target;
	}

	/// <summary>Raises the mass after a delayed zone event once every living player is above the target.</summary>
	private void UpdatePendingRaise(DEN_DeathFloor floor) {
		if (_pendingRaise is not float target) return;
		float y = floor.transform.position.y;
		if (y >= target - 0.01f || _teamMinY >= target - RAISE_MARGIN) {
			_pendingRaise = null;
			if (y < target) StartMove(floor, target);
		}
	}

	private static void SetFloorY(DEN_DeathFloor floor, float y) {
		var p = floor.transform.position;
		p.y = y;
		floor.transform.position = p;
	}

	private static void StartMove(DEN_DeathFloor floor, float y) {
		if (MoveSequence?.Invoke(floor, new object[] { y }) is IEnumerator routine) floor.StartCoroutine(routine);
	}

	private static void StartRaise(DEN_DeathFloor floor, float amount) {
		if (RaiseRoutine?.Invoke(floor, new object[] { amount }) is IEnumerator routine) floor.StartCoroutine(routine);
	}

	private bool TryMarkSeen(ulong key) => key == 0 || _seenEvents.Add(key);

	private readonly Dictionary<ulong, float> _timerSeen = new();

	/// <summary>Timer events: once per run (window &lt; 0) or once per window for repeating timers.</summary>
	private bool TryMarkSeenTimer(ulong key, float window) {
		if (key == 0) return true;
		if (window < 0f) return _seenEvents.Add(key);
		float now = Time.unscaledTime;
		if (_timerSeen.TryGetValue(key, out float last) && now - last < window) return false;
		_timerSeen[key] = now;
		return true;
	}

	private static ulong EventKey(UT_GooController controller, string method, float a = 0f, float b = 0f) {
		ulong h = MPUtil.Hash64(MPUtil.BuildFullPath(controller.transform));
		h ^= MPUtil.Hash64(method);
		h = Mix(h, a);
		h = Mix(h, b);
		return h;
	}

	private static ulong Mix(ulong h, float value) {
		return (h ^ (uint)BitConverter.SingleToInt32Bits(value)) * 1099511628211UL;
	}

	#endregion

	#region[Speed zones]

	/// <summary>
	/// Replaces the vanilla per-player speed zone check on the owner: the zone affects the shared mass only when
	/// enough living players are inside (half of 2, 2/3 of 3, 3/4 of 4+), rounded up.
	/// </summary>
	public void ApplySpeedZone(UT_GooSpeedZone zone) {
		var floor = DEN_DeathFloor.instance;
		if (floor == null) return;
		if (zone.onlyAffectSpeedWhenGooIsInZone && floor.transform.position.y <= zone.GetLowestPointInZone()) return;
		var bounds = new Bounds(Vector3.zero, zone.size);
		int alive = 0;
		int inside = 0;
		var local = ENT_Player.GetPlayer();
		if (local != null && !local.IsDead()) {
			alive++;
			if (bounds.Contains(zone.transform.InverseTransformPoint(local.transform.position))) inside++;
		}
		foreach (var kvp in RPManager.Instance.Players) {
			var container = kvp.Value;
			if (container == null || container.IsDead || container.PlayerObject == null) continue;
			if (IsSeparate(kvp.Key) || GhostSync.IsOutOfRun(kvp.Key)) continue;
			alive++;
			if (bounds.Contains(zone.transform.InverseTransformPoint(container.PlayerObject.transform.position))) inside++;
		}
		if (alive == 0) return;
		if (inside < RequiredInside(alive)) return;
		floor.SetUpdateSpeedMultiplier(zone.speedMultiplier);
	}

	/// <summary>Players needed inside a team zone: half of 2, 2/3 of 3, 3/4 of 4 and more, rounded up.</summary>
	public static int RequiredInside(int alive) {
		float fraction = alive <= 2 ? 0.5f : (alive == 3 ? 2f / 3f : 0.75f);
		return Mathf.Max(1, Mathf.CeilToInt(alive * fraction));
	}

	private sealed class TeamZone {
		public readonly HashSet<IDType> Inside = new();
		public float EnterValue = 1f;
		public float ExitValue = 1f;
		public bool Applied;
	}

	// reusable SetSpeedMult zones (secret rooms, slow zones): key = trigger path
	private readonly Dictionary<ulong, TeamZone> _teamZones = new();

	/// <summary>Owner: a player entered or left a reusable SetSpeedMult zone.</summary>
	private void UpdateTeamZone(IDType player, ulong zoneKey, bool enter, float value) {
		if (!_teamZones.TryGetValue(zoneKey, out var zone)) _teamZones[zoneKey] = zone = new TeamZone();
		if (enter) {
			zone.EnterValue = value;
			zone.Inside.Add(player);
		} else {
			zone.ExitValue = value;
			zone.Inside.Remove(player);
		}
		EvaluateTeamZone(zone);
	}

	private void EvaluateTeamZone(TeamZone zone) {
		var floor = DEN_DeathFloor.instance;
		if (floor == null) return;
		int alive = LivingMainRouteCount();
		bool on = alive > 0 && zone.Inside.Count >= RequiredInside(alive);
		if (on == zone.Applied) return;
		zone.Applied = on;
		SpeedMultRef(floor) = on ? zone.EnterValue : zone.ExitValue;
	}

	/// <summary>Owner, every frame: dead, gone, finished or shortcut players no longer hold a zone.</summary>
	private void PruneTeamZones() {
		if (_teamZones.Count == 0) return;
		foreach (var zone in _teamZones.Values) {
			zone.Inside.RemoveWhere(id => !IsLivingMainRoute(id));
			EvaluateTeamZone(zone);
		}
	}

	private bool IsLivingMainRoute(IDType id) {
		if (id == MPSteamworks.UserSteamId) {
			var local = ENT_Player.GetPlayer();
			return local != null && !local.IsDead() && !LocalOwnership && !CL_GameManager.runHasEnded;
		}
		if (!MPSteamworks.Instance.MemberIDs.Contains(id)) return false;
		if (IsSeparate(id) || GhostSync.IsOutOfRun(id)) return false;
		return RPManager.Instance.Players.TryGetValue(id, out var c) && c != null && !c.IsDead;
	}

	private int LivingMainRouteCount() {
		int n = 0;
		foreach (var id in MPSteamworks.Instance.MemberIDs) if (IsLivingMainRoute(id)) n++;
		return n;
	}

	#endregion

	#region[Owner simulation]

	/// <summary>Snapshot of the owner floor around one Update, used by the patch.</summary>
	public struct HostFrame {
		public bool Valid;
		public bool Client;
		public float Ease;
		public float Speed0;
		public float Y0;
	}

	/// <summary>Called before the owner's DEN_DeathFloor.Update: patches team inputs into it.</summary>
	public HostFrame BeginHost(DEN_DeathFloor floor) {
		var frame = new HostFrame { Speed0 = floor.speed };
		try {
			// a save load hides the mass at y=-50 before calling LoadDataFromSave; keep the shared state instead
			// (scripted hides use -600/-5000/-100000 and must stay)
			if (_hasState && floor.transform.position.y > -60f && floor.transform.position.y < -40f) {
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
			UpdatePendingRaise(floor);
			PruneTeamZones();
			InMassUpdate = true;
			frame.Valid = true;
		} catch (Exception ex) {
			InMassUpdate = false;
			MPMain.LogError($"[MassSync] host frame: {ex}");
		}
		return frame;
	}

	/// <summary>Called after the owner's DEN_DeathFloor.Update: fixes the rubberband distance and captures the state.</summary>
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

	/// <summary>Restores the owner floor fields changed for the patched Update.</summary>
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
		bool localAlive = local != null && !local.IsDead() && !CL_GameManager.runHasEnded;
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
			// finished or quit: its model may still stand at the last position
			if (GhostSync.IsOutOfRun(kvp.Key)) continue;
			bool fresh = _progress.TryGetValue(kvp.Key, out var report) && Time.unscaledTime - report.Time <= PROGRESS_STALE;
			// a player on a shortcut is in another coordinate frame and does not take part in the shared mass
			if (fresh && report.Separate) continue;
			Vector3 pos = container.PlayerObject.transform.position;
			float travel;
			int ordinal;
			if (fresh) {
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

		_teamMinY = count == 0 ? float.PositiveInfinity : minY;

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

	/// <summary>Level ordinal from the player's latest progress report.</summary>
	internal bool TryGetOrdinal(IDType id, out int ordinal) {
		ordinal = -1;
		if (!_progress.TryGetValue(id, out var report) || Time.unscaledTime - report.Time > PROGRESS_STALE) return false;
		ordinal = report.Ordinal;
		return ordinal >= 0;
	}

	internal static int LocalOrdinal() {
		if (!WorldLoader.initialized || WorldLoader.instance == null) return -1;
		var level = WorldLoader.GetCurrentLevelFromBounds()?.GetLevel();
		if (level != null) {
			int ord = SeedSplit.Instance.OrdinalOf(level);
			if (ord >= 0) return ord;
		}
		var player = ENT_Player.GetPlayer();
		return player != null ? OrdinalAt(player.transform.position) : -1;
	}

	/// <summary>True if a fresh progress report says this player is on a shortcut in another coordinate frame.</summary>
	internal bool IsSeparate(IDType id, float maxAge = PROGRESS_STALE) =>
		_progress.TryGetValue(id, out var report)
		&& Time.unscaledTime - report.Time <= maxAge
		&& report.Separate;

	/// <summary>Diagnostics: the last progress report of a remote player.</summary>
	internal string ProgressInfo(IDType id) =>
		_progress.TryGetValue(id, out var report)
			? $"ord={report.Ordinal} separate={report.Separate} phantom={report.Phantom} age={Time.unscaledTime - report.Time:0.0}s"
			: "no progress";

	/// <summary>True if a fresh progress report says this player runs a locked-out phantom mass.</summary>
	private bool IsPhantom(IDType id) =>
		_progress.TryGetValue(id, out var report)
		&& Time.unscaledTime - report.Time <= PROGRESS_STALE
		&& report.Phantom;

	/// <summary>True if a fresh progress report says this player is hidden inside a rest chamber.</summary>
	internal bool IsChamber(IDType id) =>
		_progress.TryGetValue(id, out var report)
		&& Time.unscaledTime - report.Time <= PROGRESS_STALE
		&& report.Chamber;

	/// <summary>Effective team value of a mass buff: sum over living players / (N / 2).</summary>
	public float EffectiveBuff(string id, float localValue) {
		if (id != "massResist" && id != "massSpeedMult" && id != "massSlow") return localValue;
		var local = ENT_Player.GetPlayer();
		float sum = local != null && !local.IsDead() ? localValue : 0f;
		foreach (var kvp in _progress) {
			if (Time.unscaledTime - kvp.Value.Time > PROGRESS_STALE) continue;
			if (kvp.Value.Separate) continue;
			if (!RPManager.Instance.Players.TryGetValue(kvp.Key, out var container)
				|| container == null || container.IsDead) continue;
			if (GhostSync.IsOutOfRun(kvp.Key)) continue;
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
			// the owner owns the wake state; force it true for this frame so a lagging state packet cannot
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
		// between packets the owner keeps moving; extrapolate a little so the client mass does not step
		if (!IsOwner && _state.Active) {
			float age = Mathf.Min(Time.unscaledTime - _lastStateTime, MAX_EXTRAPOLATION);
			if (age > 0f) p.y += _velocity * age;
		}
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
	private static readonly AccessTools.FieldRef<DEN_DeathFloor, float> SpeedIncreaseRateMultiplierRef =
		AccessTools.FieldRefAccess<DEN_DeathFloor, float>("speedIncreaseRateMultiplier");

	private static readonly MethodInfo? MoveSequence =
		AccessTools.Method(typeof(DEN_DeathFloor), "MoveToHeightSequence");
	private static readonly MethodInfo? RaiseRoutine =
		AccessTools.Method(typeof(DEN_DeathFloor), "RaiseOverTimeRoutine");

	#endregion
}

#region[Patches]

[HarmonyPatch(typeof(DEN_DeathFloor), nameof(DEN_DeathFloor.Update))]
public static class Patch_MassSync_Update {
	private static bool Prefix(DEN_DeathFloor __instance, ref MassSync.HostFrame __state) {
		try {
			if (!MassSync.Active || DEN_DeathFloor.instance != __instance) return true;
			if (MassSync.IsOwner) {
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
			if (__state.Valid) {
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
			if (__state.Valid) MassSync.Instance.EndHostCleanup(__instance, __state);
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

// A non-owner's local mass changes are dropped while it mirrors the owner; scripted events are forwarded by the
// UT_GooController patch instead. Direct calls run again once the client falls back to local simulation.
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

	private static bool Prefix() => !MassSync.Mirroring;
}

[HarmonyPatch]
public static class Patch_MassSync_GooController {
	private static IEnumerable<MethodBase> TargetMethods() {
		var type = typeof(UT_GooController);
		yield return AccessTools.Method(type, nameof(UT_GooController.ResetAffectors));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetSpeed), new[] { typeof(float) });
		yield return AccessTools.Method(type, nameof(UT_GooController.AdjustSpeed));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetSpeedMult));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetSpeedIncreaseMultiplier));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetRubberbandActive));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetActive));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetHeight), new[] { typeof(float) });
		yield return AccessTools.Method(type, nameof(UT_GooController.SetHeightRelativeToController));
		yield return AccessTools.Method(type, nameof(UT_GooController.SetHeightRelativeToControllerIfAbove));
		yield return AccessTools.Method(type, nameof(UT_GooController.MoveToTransformHeight));
		yield return AccessTools.Method(type, nameof(UT_GooController.SlowMoveToTransformHeightIfAbove));
		yield return AccessTools.Method(type, nameof(UT_GooController.RaiseOverTime));
	}

	private static bool Prefix(UT_GooController __instance, MethodBase __originalMethod, object[] __args) {
		try {
			return MassSync.Instance.BeforeControllerEvent(__instance, __originalMethod, __args);
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] event prefix: {ex}");
			return true;
		}
	}
}

// Automatic trigger-zone events are deduplicated and their height raises wait for the team.
[HarmonyPatch(typeof(UT_TriggerZone), "OnTriggerEnter")]
public static class Patch_MassSync_ZoneEnter {
	private static void Prefix(UT_TriggerZone __instance, Collider other) => MassSync.PushZoneTrigger(__instance, other, true);
	private static Exception? Finalizer(Exception? __exception) {
		MassSync.PopZoneTrigger();
		return __exception;
	}
}

[HarmonyPatch(typeof(UT_TriggerZone), "OnTriggerExit")]
public static class Patch_MassSync_ZoneExit {
	private static void Prefix(UT_TriggerZone __instance, Collider other) => MassSync.PushZoneTrigger(__instance, other, false);
	private static Exception? Finalizer(Exception? __exception) {
		MassSync.PopZoneTrigger();
		return __exception;
	}
}

// Mass-position triggers fire on every machine from the shared height; mark only the automatic per-frame Check,
// so a button that invokes Check() itself stays a deliberate action and can be pressed repeatedly.
[HarmonyPatch(typeof(UT_GooTrigger), "Update")]
public static class Patch_MassSync_GooTrigger {
	private static void Prefix() => MassSync.PushMassTrigger();
	private static Exception? Finalizer(Exception? __exception) {
		MassSync.PopMassTrigger();
		return __exception;
	}
}

// Vanilla speed zones are per-player; in shared mode the mass owner applies them for the team.
[HarmonyPatch(typeof(UT_GooSpeedZone), "Update")]
public static class Patch_MassSync_SpeedZone {
	private static bool Prefix(UT_GooSpeedZone __instance) {
		try {
			if (!MassSync.Active) return true;
			if (MassSync.IsOwner) {
				MassSync.Instance.ApplySpeedZone(__instance);
				return false;
			}
			return !MassSync.Mirroring;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] speed zone: {ex}");
			return true;
		}
	}
}

// A rest chamber hides the world (and the mass object) on this client, so the local player must hand the mass off.
[HarmonyPatch(typeof(UT_ChamberLoader), nameof(UT_ChamberLoader.EnterChamber))]
public static class Patch_MassSync_ChamberEnter {
	private static void Postfix() {
		try {
			MassSync.InChamber = true;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] chamber enter: {ex}");
		}
	}
}

[HarmonyPatch(typeof(UT_ChamberLoader), nameof(UT_ChamberLoader.LeaveChamber))]
public static class Patch_MassSync_ChamberLeave {
	private static void Postfix() {
		try {
			MassSync.InChamber = false;
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] chamber leave: {ex}");
		}
	}
}

#endregion

// Perk descriptions show the team value of mass buffs: base / (N / 2), the same factor EffectiveBuff applies.
[HarmonyPatch(typeof(Perk), nameof(Perk.GetDescription))]
public static class Patch_MassSync_PerkDescription {
	private static readonly string[] MassBuffs = { "massResist", "massSpeedMult", "massSlow" };

	private static void Prefix(Perk __instance, out List<(BuffContainer.Buff buff, float amount)>? __state) {
		__state = null;
		try {
			if (!MassSync.SharedMode) return;
			int members = Mathf.Max(1, MPSteamworks.Instance?.MemberIDs?.Count ?? 1);
			if (members <= 2) return; // factor 2/N is 1 for two players
			float factor = 2f / members;
			// GetDescription switches to the player's own copy of the perk when it has one; scale both
			var perks = new List<Perk> { __instance };
			var owned = ENT_Player.GetPlayer()?.GetPerk(__instance.id);
			if (owned != null && owned != __instance) perks.Add(owned);
			foreach (var perk in perks) {
				if (perk?.buff?.buffs == null) continue;
				foreach (var buff in perk.buff.buffs) {
					if (buff == null || Array.IndexOf(MassBuffs, buff.id) < 0) continue;
					__state ??= new List<(BuffContainer.Buff, float)>();
					__state.Add((buff, buff.maxAmount));
					buff.maxAmount *= factor;
				}
			}
		} catch (Exception ex) {
			MPMain.LogError($"[MassSync] perk description: {ex}");
		}
	}

	private static Exception? Finalizer(Exception? __exception, List<(BuffContainer.Buff buff, float amount)>? __state) {
		if (__state != null) foreach (var (buff, amount) in __state) buff.maxAmount = amount;
		return __exception;
	}
}

// UT_Timer events are automatic and run on every client that started the timer: deduplicate them on the owner.
[HarmonyPatch(typeof(UT_Timer), "Update")]
public static class Patch_MassSync_Timer {
	private static void Prefix(UT_Timer __instance) => MassSync.PushTimer(__instance);
	private static Exception? Finalizer(Exception? __exception) {
		MassSync.PopTimer();
		return __exception;
	}
}
