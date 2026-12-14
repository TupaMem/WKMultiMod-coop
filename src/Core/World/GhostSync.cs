using HarmonyLib;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Patch;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using static WKMPMod.UI.UI_Manager;

namespace WKMPMod.World;

/// <summary>
/// Co-op death, ghosts, revival and the all-dead end.
/// <para>
/// The host owns the ghost set and the team death counter. Every death is reported to the host: a ghost death is
/// added to the set, a disk-save death is removed from it (that player comes back through the vanilla revive
/// sequence). A ghost gets a free camera that follows living players; a living player can revive a ghost at a rest
/// room station for <c>10 x deaths of the reviver's team</c> roaches (capped at 99, see <see cref="CoopTeams"/>),
/// paid from the reviver's wallet. The revived player is loaded from the save captured at death with the original
/// disk wipe rules, without reloading the world.
/// </para>
/// <para>
/// The run is over when every member is a ghost, waits in the late-join lobby, or has left the run (finished and
/// sits at the score screen / main menu), and at least one ghost is left. Then the ghosts get the vanilla game-over
/// sequence. A player that finishes does not end the run for the others.
/// </para>
/// <para>
/// Iron Knuckle always produces ghosts and forbids revival. A disk save is used only when its respawn point is not
/// below the shared mass (otherwise the player would spawn inside the mass and die again).
/// </para>
/// </summary>
public class GhostSync : Singleton<GhostSync>, ISyncModule {
	#region[Data]

	// Packet kinds on the WorldStateSync channel. 0..5 are used by MassSync.
	public const byte KIND_DEATH = 6;      // player -> host: bool isGhost
	public const byte KIND_STATE = 7;      // host -> everyone: ushort deaths, byte flags, byte count, ids
	public const byte KIND_REVIVE_REQ = 8; // client -> host: ulong target, bool hasPos, pos, float yaw
	public const byte KIND_REVIVE = 9;     // host -> everyone: ulong target, ulong requester, int price, bool hasPos, pos, yaw
	public const byte KIND_LATE_JOIN = 14; // joining client -> host: this player enters the running scene as a ghost

	private const byte FLAG_ALL_DEAD = 1 << 0;

	private const float STATE_INTERVAL = 0.5f;
	private const float REQUEST_TIMEOUT = 6f;
	private const float ALL_DEAD_DELAY = 3f;

	private readonly HashSet<IDType> _ghosts = new();
	private readonly TickTimer _stateTick = new TickTimer(STATE_INTERVAL, true, staggered: true);

	// deaths per wallet key (team, or the player alone) in this run
	private readonly Dictionary<string, int> _deaths = new();
	private bool _allDead;
	// host: members that were seen inside this run (so a member still loading is not "out of the run")
	private readonly HashSet<IDType> _everInRun = new();
	private string _publishedInRun = "";
	private readonly TickTimer _inRunTick = new TickTimer(0.5f, true, staggered: true);
	private readonly TickTimer _runFlagTick = new TickTimer(0.5f, true, staggered: true);

	/// <summary>Member data: "1" while the member plays the run (alive or ghost), "0" once it left it.</summary>
	public const string MEMBER_IN_RUN = "in run";
	private bool _dirty;
	private bool _ended;

	// death snapshot for the local ghost revive
	private ENT_Player.SaveData? _localSave;
	private bool _localGhost;
	// host: members waiting in the late-join lobby; not living, not revivable, so they don't block all-dead
	private readonly HashSet<IDType> _lateJoiners = new();
	private bool _localGhostSeparate;

	private IDType _pendingTarget;
	private float _pendingTime;

	public string ModuleName => "GhostSync";
	public bool IsEnabled { get; set; } = true;

	/// <summary>World position to revive at while the requester is inside a rest chamber.</summary>
	internal static Vector3? ChamberExitPosition;
	internal static float ChamberExitYaw;

	/// <summary>The local client chose JOIN RUN in the late-join lobby and must become a ghost on spawn.</summary>
	public static bool PendingLateJoin { get; set; }

	// a ghost left alone in a shortcut reloads the run on the main route; its death save survives the reload
	private static ENT_Player.SaveData? _carriedSave;
	private static bool _reloadingFromShortcut;
	// a revive that waits for the main-route reload (the ghost's world was a shortcut frame)
	private static (Vector3 pos, float yaw, bool hasPos)? _pendingRevive;

	private static readonly AccessTools.FieldRef<ENT_Player, bool> HideHandsRef =
		AccessTools.FieldRefAccess<ENT_Player, bool>("hideHands");

	/// <summary>
	/// A death while the hands hold something leaves them mid-interaction: the grab stays latched and the interaction
	/// locks stay on (no release, no Esc). Let go of everything and clear those locks.
	/// </summary>
	/// <summary>Diagnostics: dead/lock flags and what each hand holds.</summary>
	internal static string HandsState(ENT_Player p) {
		try {
			var parts = new List<string>();
			for (int i = 0; i < p.hands.Length; i++) parts.Add(p.hands[i] == null ? "null" : $"#{i}:{(p.hands[i].inventoryHand?.currentItem == null ? "empty" : "held")}");
			return $"dead={p.IsDead()} locked={p.IsLocked()} hands=[{string.Join(", ", parts)}]";
		} catch (Exception ex) {
			return $"hands state failed: {ex.Message}";
		}
	}

	/// <summary>Diagnostics: game flags that gate input, physics and the death state.</summary>
	internal static string GameFlags() {
		var gm = CL_GameManager.gMan;
		return gm == null ? "gMan=null" : $"lockPlayer={gm.lockPlayer} lockInput={gm.lockPlayerInput} paused={gm.isPaused} reviving={gm.IsReviving()} timeScale={Time.timeScale}";
	}

	internal static void ResetHands(ENT_Player p) {
		try {
			if (p?.hands != null) {
				foreach (var hand in p.hands) {
					if (hand == null) continue;
					hand.EndInteraction(endAll: true);
					hand.DropHand(skipWait: true);
					hand.SetLocked(false);
					hand.SetCanInteract(true);
					hand.SetHandWait(0f);
				}
			}
			HideHandsRef(p) = false;
			p.UnLock();
			if (CL_GameManager.gMan != null) CL_GameManager.gMan.lockPlayer = false;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] reset hands: {ex}");
		}
	}
	private float _shortcutEmptySince = -1f;
	private const float SHORTCUT_EMPTY_DELAY = 3f;

	/// <summary>The local client became host while waiting in the late-join lobby: it is not living either.</summary>
	public static void MarkLocalLateJoinHost() {
		try {
			if (!MPSteamworks.IsHost || !MPCore.IsInLobby) return;
			Instance._lateJoiners.Add(MPSteamworks.UserSteamId);
			Instance.RecomputeAllDead();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] late join host: {ex}");
		}
	}

	/// <summary>The local client is waiting in the late-join lobby: not living, so it must not block the all-dead end.</summary>
	public static void NotifyLateJoinLobby() {
		try {
			if (MPSteamworks.IsHost || !MPCore.IsInLobby) return;
			SendLateJoin(0);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] late join lobby: {ex}");
		}
	}

	#endregion

	#region[Static accessors]

	/// <summary>Revival is available in this run (co-op, not Iron Knuckle).</summary>
	public static bool ReviveAvailable {
		get {
			try {
				return MPCore.IsInLobby && CL_GameManager.gMan != null && !CL_GameManager.IsIronKnuckle() && RevivesEnabled;
			} catch {
				return false;
			}
		}
	}

	public static bool LocalIsGhost => Instance._localGhost;

	/// <summary>The local ghost died on a shortcut and should watch players in the same shortcut first.</summary>
	public static bool LocalGhostSeparate => Instance._localGhostSeparate;

	public static int GhostCount => Instance._ghosts.Count;

	/// <summary>Cheapest revive among the current ghosts (perk page button label).</summary>
	public static int Price {
		get {
			int best = int.MaxValue;
			foreach (var id in Instance._ghosts) best = Math.Min(best, PriceFor(id));
			return best == int.MaxValue ? 0 : best;
		}
	}

	/// <summary>
	/// Revive price of a ghost: the host's price per death (lobby setting, 10 by default, 0 = free) x deaths of the
	/// ghost's team (solo: its own deaths), capped at 99.
	/// </summary>
	public static int PriceFor(IDType ghost) {
		Instance._deaths.TryGetValue(CoopTeams.KeyOf(ghost), out int deaths);
		return Mathf.Min(99, Math.Max(1, deaths) * Math.Max(0, PricePerDeath));
	}

	/// <summary>The host did not turn revives off in the lobby (price per death -1).</summary>
	public static bool RevivesEnabled => PricePerDeath >= 0;

	public static int PricePerDeath {
		get {
			try {
				string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.REVIVE_PRICE);
				return int.TryParse(raw, out int price) && price >= -1 ? price : 10;
			} catch {
				return 10;
			}
		}
	}

	/// <summary>
	/// While we are in a run, a member that left it keeps its lobby seat but has no puppet here, and its member data
	/// does not bring the puppet back.
	/// </summary>
	public static bool HasLeftRun(IDType id) => CL_GameManager.gMan != null && !CL_GameManager.runHasEnded && IsOutOfRun(id);

	/// <summary>The member left the run (finished or quit to the menu); it no longer counts as a living player.</summary>
	public static bool IsOutOfRun(IDType id) {
		try {
			return MPSteamworks.Instance.GetMemberData(id, MEMBER_IN_RUN) == "0";
		} catch {
			return false;
		}
	}

	public static List<IDType> GhostIds {
		get {
			var list = Instance._ghosts.ToList();
			list.Sort();
			return list;
		}
	}

	public static bool IsGhost(IDType id) => Instance._ghosts.Contains(id);

	public static string NameOf(IDType id) {
		try {
			if (id == MPSteamworks.UserSteamId) return SteamClient.Name;
			if (RPManager.Instance != null
				&& RPManager.Instance.Players.TryGetValue(id, out var container)
				&& !string.IsNullOrEmpty(container.PlayerName)) {
				return container.PlayerName;
			}
			return new Friend(id).Name;
		} catch {
			return id.ToString();
		}
	}

	/// <summary>Living player asks the host to revive a ghost at the station.</summary>
	public static bool RequestRevive(IDType target) {
		try {
			var self = Instance;
			if (!ReviveAvailable || !self._ghosts.Contains(target)) return false;
			var local = ENT_Player.GetPlayer();
			if (local == null || local.IsDead()) return false;
			int price = PriceFor(target);
			if (CL_GameManager.GetRoaches() < price) return false;

			Vector3 pos = local.transform.position;
			float yaw = local.transform.eulerAngles.y;
			if (ChamberExitPosition is Vector3 exit) {
				pos = exit;
				yaw = ChamberExitYaw;
			}

			if (MPSteamworks.IsHost) {
				self.HostHandleRevive(MPSteamworks.UserSteamId, target, pos, yaw, true);
			} else {
				self._pendingTarget = target;
				self._pendingTime = Time.unscaledTime;
				var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
				writer.Put(KIND_REVIVE_REQ);
				writer.Put(target);
				writer.Put(true);
				writer.Put(pos);
				writer.Put(yaw);
				MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
			}
			return true;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] request revive: {ex}");
			return false;
		}
	}

	#endregion

	#region[Module lifecycle]

	private GhostSync() {
		EventBusNet.OnPlayerDisconnected += OnPlayerDisconnected;
		EventBusNet.OnLobbyHostChanged += OnLobbyHostChanged;
	}

	/// <summary>
	/// Publishes this member's in-run flag. MPCore calls it every frame: on the menu ReadyUpdate does not run,
	/// and a member that quit mid-run must still say it left the run.
	/// </summary>
	public static void PublishRunFlag() {
		if (!MPCore.IsInLobby || !Instance._runFlagTick.TryTick()) return;
		try {
			string inRun = CL_GameManager.gMan != null && !CL_GameManager.runHasEnded ? "1" : "0";
			if (inRun != Instance._publishedInRun || MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MEMBER_IN_RUN) != inRun) {
				Instance._publishedInRun = inRun;
				MPSteamworks.Instance.SetMemberData(MEMBER_IN_RUN, inRun);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] in-run flag: {ex}");
		}
	}

	public void ReadyUpdate(float deltaTime) {
		if (!MPCore.IsInLobby || !_inRunTick.TryTick()) return;
		try {
			if (!MPSteamworks.IsHost || CL_GameManager.gMan == null) return;
			foreach (var id in MPSteamworks.Instance.MemberIDs) {
				if (MPSteamworks.Instance.GetMemberData(id, MEMBER_IN_RUN) == "1") _everInRun.Add(id);
			}
			RecomputeAllDead();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] in-run flag: {ex}");
		}
	}

	public void SyncUpdate(float deltaTime) {
		if (!MPCore.CanSync) return;
		if (PendingLateJoin) UpdateLateJoin();
		UpdateEmptyShortcut();
		if (_pendingTarget != 0 && Time.unscaledTime - _pendingTime > REQUEST_TIMEOUT) {
			_pendingTarget = 0;
			MPCore.SystemMessage("Revive request timed out.", UIDisplayType.TipHeader, 4f);
		}
		if (MPSteamworks.IsHost && (_dirty || _stateTick.TryTick())) {
			_dirty = false;
			BroadcastState();
		}
	}

	public void OnResetMap() {
		ResetRun();
		// loading the main menu abandons a late join that never reached the run
		if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Main-Menu")
			PendingLateJoin = false;
	}

	public void OnLeave() => ResetRun();

	public void OnEnd() => ResetRun();

	private void ResetRun() {
		_ghosts.Clear();
		_lateJoiners.Clear();
		_deaths.Clear();
		_everInRun.Clear();
		_allDead = false;
		_dirty = false;
		_ended = false;
		_localSave = null;
		_localGhost = false;
		_localGhostSeparate = false;
		_pendingTarget = 0;
		ChamberExitPosition = null;
		GhostCamera.Stop();
		ReviveUI.Refresh();
	}

	private void OnLobbyHostChanged(Friend oldHost, bool isHost) {
		try {
			if (!isHost) return;
			// the old host is gone; take over the ghost set and republish it
			_ghosts.Remove(oldHost.Id);
			RecomputeAllDead();
			_dirty = true;
			ReviveUI.Refresh();
			MPMain.LogInfo("[GhostSync] took over the ghost set after host migration");
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] host changed: {ex}");
		}
	}

	private void OnPlayerDisconnected(SteamId steamId) {
		try {
			if (!MPSteamworks.IsHost) return;
			_ghosts.Remove(steamId.Value);
			_lateJoiners.Remove(steamId.Value);
			RecomputeAllDead();
			_dirty = true;
			ReviveUI.Refresh();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] disconnect: {ex}");
		}
	}

	#endregion

	#region[Late join]

	/// <summary>
	/// A client that joined mid-run loads the same seed and becomes a ghost instead of a living player.
	/// The host adds it to the ghost set without counting a team death.
	/// </summary>
	/// <summary>
	/// A ghost that died on a shortcut watches the players of that shortcut. When none of them is alive there any more,
	/// the shortcut is unloaded on this client by reloading the run (same seed, main route) as a ghost, so it can
	/// follow every living player and be revived at their stations.
	/// </summary>
	private void UpdateEmptyShortcut() {
		if (!_localGhost || !_localGhostSeparate || _ended || PendingLateJoin) {
			_shortcutEmptySince = -1f;
			return;
		}
		bool anyoneThere = false;
		foreach (var id in MPSteamworks.Instance.MemberIDs) {
			if (id == MPSteamworks.UserSteamId || _ghosts.Contains(id) || IsOutOfRun(id)) continue;
			if (MassSync.Instance.IsSeparate(id)) { anyoneThere = true; break; }
		}
		if (anyoneThere) {
			_shortcutEmptySince = -1f;
			return;
		}
		if (_shortcutEmptySince < 0f) {
			_shortcutEmptySince = Time.unscaledTime;
			return;
		}
		if (Time.unscaledTime - _shortcutEmptySince < SHORTCUT_EMPTY_DELAY) return;
		var data = MPGameModeManager.CurrentData;
		if (data == null) return;
		_shortcutEmptySince = -1f;
		_carriedSave = _localSave;
		_reloadingFromShortcut = true;
		PendingLateJoin = true;
		MPMain.LogInfo("[GhostSync] shortcut is empty, reloading the run on the main route as a ghost");
		// the seed epochs and wallets belong to the running run: do not reset them
		MPGameModeManager.LoadGameMode(data, resetEpochs: false);
	}

	/// <summary>
	/// The revive point is in another coordinate frame than this ghost's world (it died on a shortcut, the station is on
	/// the main route): reload the run on the main route first, then revive there.
	/// </summary>
	private void ReloadThenRevive(Vector3 pos, float yaw) {
		var data = MPGameModeManager.CurrentData;
		if (data == null) {
			LocalRevive(pos, yaw, true);
			return;
		}
		_pendingRevive = (pos, yaw, true);
		_carriedSave = _localSave;
		_reloadingFromShortcut = true;
		PendingLateJoin = true;
		MPMain.LogInfo("[GhostSync] revive point is on the main route, reloading this ghost onto it first");
		MPGameModeManager.LoadGameMode(data, resetEpochs: false);
	}

	private void UpdateLateJoin() {
		if (!MPCore.CanSync || CL_GameManager.gMan == null) return;
		var local = ENT_Player.GetPlayer();
		if (local == null) return;
		if (CL_GameManager.runHasEnded) {
			PendingLateJoin = false;
			return;
		}
		if (_localGhost || local.IsDead()) {
			PendingLateJoin = false;
			return;
		}
		if (CL_GameManager.gMan.IsReviving()) return;

		PendingLateJoin = false;
		_localGhost = true;
		_localGhostSeparate = MassSync.LocalOwnership;
		if (_reloadingFromShortcut) {
			// back from an emptied shortcut: keep the real death snapshot, the host already knows this ghost
			_reloadingFromShortcut = false;
			_localSave = _carriedSave;
			_carriedSave = null;
			if (_pendingRevive is var (rPos, rYaw, rHas)) {
				_pendingRevive = null;
				LocalRevive(rPos, rYaw, rHas);
				MPMain.LogInfo("[GhostSync] reloaded on the main route and revived");
				return;
			}
			try { local.Kill("", null); } catch (Exception ex) { MPMain.LogError($"[GhostSync] shortcut reload kill: {ex}"); }
			GhostCamera.Begin(local);
			ReviveUI.Refresh();
			MPMain.LogInfo("[GhostSync] ghost reloaded on the main route");
			return;
		}
		// the fresh spawn is the late joiner's "death snapshot": revive restores the starting kit and a hammer
		CaptureLocalSave(local);

		if (MPSteamworks.IsHost) {
			// promoted to host while still in the late-join lobby: register locally, nobody to tell
			_lateJoiners.Remove(MPSteamworks.UserSteamId);
			_ghosts.Add(MPSteamworks.UserSteamId);
			RecomputeAllDead();
			_dirty = true;
		} else {
			SendLateJoin(1);
		}
		try {
			local.Kill("", null);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] late join kill: {ex}");
		}
		GhostCamera.Begin(local);
		try {
			MPCore.SystemMessage("You joined the run as a ghost. Wait for a living player to revive you at a rest-room machine.",
				UIDisplayType.TipHeader, 6f);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] late join message: {ex}");
		}
		ReviveUI.Refresh();
		MPMain.LogInfo("[GhostSync] late join: local player is a ghost");
	}

	private static void SendLateJoin(byte stage) {
		try {
			// during host migration HostSteamId still points at the old owner, so address the lobby owner
			ulong host = 0;
			try { host = MPSteamworks.Instance._currentLobby.Owner.Id.Value; } catch { }
			if (host == 0) host = MPSteamworks.Instance.HostSteamId;
			var writer = GetWriter(MPSteamworks.UserSteamId, host, PacketType.WorldStateSync);
			writer.Put(KIND_LATE_JOIN);
			writer.Put(stage);
			MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] late join packet: {ex}");
		}
	}

	#endregion

	#region[Death]

	/// <summary>
	/// Called from the <see cref="CL_GameManager.Die"/> prefix while the local player is already dead.
	/// Returns true to let the vanilla death/revive sequence run, false when this death becomes a ghost.
	/// </summary>
	public bool HandleLocalDeath(string type, ENT_Player local) {
		if (!MPCore.IsInLobby || CL_GameManager.gMan == null) return true;
		if (CL_GameManager.runHasEnded) return true;
		if (local == null || !local.IsDead()) return true;
		if (_localGhost) return false;
		if (CL_GameManager.gMan.IsReviving()) return true;

		var disk = CL_GameManager.IsIronKnuckle()
			? null
			: CL_SaveManager.GetMostRecentSaveStateByType(CL_SaveManager.SaveState.SaveType.disk, includeEmpty: false);
		if (disk != null && !IsSaveFlooded(disk)) {
			// vanilla ReviveSequence loads the disk save; this death is not a ghost
			ReportLocalDeath(false);
			return true;
		}

		MPMain.LogInfo($"[GhostSync] death: {HandsState(local)}");
		CaptureLocalSave(local);
		ReportLocalDeath(true);
		_localGhost = true;
		_localGhostSeparate = MassSync.LocalOwnership;

		// no KillEffects: its "death" sound set is the death music sting; the black-and-white dead view stays
		ResetHands(local);
		try {
			StatManager.sessionStats.UpdateStatistic("deaths", 1,
				StatManager.Statistic.DataType.Int, StatManager.Statistic.ModType.Add);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] death stat: {ex}");
		}

		try {
			// vanilla Die invokes this; M_Chamber uses it to leave a rest chamber, so a ghost is not stuck in a hidden world
			CL_GameManager._onPlayerDeath?.Invoke();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] death event: {ex}");
		}

		GhostCamera.Begin(local);
		try {
			MPCore.SystemMessage("You are a ghost. Jump / Crouch switch the watched player; revive at a rest-room machine.",
				UIDisplayType.TipHeader, 6f);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] ghost message: {ex}");
		}
		ReviveUI.Refresh();
		MPMain.LogInfo($"[GhostSync] local player became a ghost ({type})");
		return false;
	}

	private void ReportLocalDeath(bool ghost) {
		IDType id = MPSteamworks.UserSteamId;
		if (ghost) _ghosts.Add(id);
		else _ghosts.Remove(id);

		if (MPSteamworks.IsHost) {
			AddDeath(id);
			RecomputeAllDead();
			_dirty = true;
		} else {
			var writer = GetWriter(id, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_DEATH);
			writer.Put(ghost);
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		}
		ReviveUI.Refresh();
	}

	private void CaptureLocalSave(ENT_Player local) {
		var state = new CL_SaveManager.SaveState { type = CL_SaveManager.SaveState.SaveType.disk };
		try {
			state.UpdatePlayerData(local);
			MPMain.LogInfo("[GhostSync] death save captured");
		} catch (Exception ex) {
			// the position block can fail inside a chamber; inventory/perks are already captured by then
			MPMain.LogError($"[GhostSync] capture save: {ex}");
		}
		_localSave = state.playerData;
		if (_localSave == null) MPMain.LogWarning("[GhostSync] death save is empty, revive will use the bare player");
	}

	/// <summary>True when the disk save spawns below the shared mass and cannot be used.</summary>
	private static bool IsSaveFlooded(CL_SaveManager.SaveState save) {
		try {
			if (save?.levelData == null || save.levelData.Count == 0) return false;
			var level = save.levelData[0];
			if (level == null || string.IsNullOrEmpty(level.levelName)) return false;
			if (!TryGetMassY(out float massY)) return false;
			if (!ReviveAlign.TryGetLevelPose(level.levelName, out var levelPos, out var levelRot)) {
				MPMain.LogWarning($"[GhostSync] disk save level {level.levelName} pose unknown, allowing it");
				return false;
			}
			Vector3 world = levelPos + levelRot * level.playerRespawnPositionRelativeToLevel;
			// DEN_DeathFloor kills below its center by one meter
			bool flooded = world.y < massY - 1f;
			if (flooded) {
				MPMain.LogInfo($"[GhostSync] disk save flooded: respawn y {world.y:0.##} < mass {massY:0.##}");
			}
			return flooded;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] flood check: {ex}");
			return false;
		}
	}

	private static bool TryGetMassY(out float y) {
		y = 0f;
		try {
			if (MassSync.TryGetSharedY(out y)) return true;
			var floor = DEN_DeathFloor.instance;
			if (floor != null) {
				y = floor.transform.position.y;
				return true;
			}
		} catch {
			// ignore
		}
		return false;
	}

	#endregion

	#region[Network]

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			if (kind == KIND_LATE_JOIN) {
				if (!MPSteamworks.IsHost || senderId == MPSteamworks.UserSteamId) return;
				if (!MPSteamworks.Instance.MemberIDs.Contains(senderId)) return;
				if (CL_GameManager.gMan == null || CL_GameManager.runHasEnded) return;
				byte stage = reader.GetByte();
				if (stage == 0) {
					// waiting in the lobby for trinkets: not living, otherwise all-dead never fires
					if (!_lateJoiners.Add(senderId)) return;
					RecomputeAllDead();
					MPMain.LogInfo($"[GhostSync] late joiner waiting in lobby {senderId}");
					return;
				}
				_lateJoiners.Remove(senderId);
				if (!_ghosts.Add(senderId)) return;
				RecomputeAllDead();
				_dirty = true;
				ReviveUI.Refresh();
				MPMain.LogInfo($"[GhostSync] late join ghost {senderId}");
				return;
			}

			if (kind == KIND_DEATH) {
				if (!MPSteamworks.IsHost || senderId == MPSteamworks.UserSteamId) return;
				if (!MPSteamworks.Instance.MemberIDs.Contains(senderId)) return;
				bool ghost = reader.GetBool();
				if (ghost) _ghosts.Add(senderId);
				else _ghosts.Remove(senderId);
				AddDeath(senderId);
				RecomputeAllDead();
				_dirty = true;
				ReviveUI.Refresh();
				return;
			}

			if (kind == KIND_STATE) {
				if (MPSteamworks.IsHost) return;
				byte teams = reader.GetByte();
				var deaths = new Dictionary<string, int>();
				for (int i = 0; i < teams; i++) deaths[reader.GetString()] = reader.GetUShort();
				byte flags = reader.GetByte();
				byte count = reader.GetByte();
				var ids = new List<IDType>(count);
				for (int i = 0; i < count; i++) ids.Add(reader.GetULong());
				bool allDead = (flags & FLAG_ALL_DEAD) != 0;

				bool changed = allDead != _allDead || _ghosts.Count != ids.Count
					|| deaths.Count != _deaths.Count
					|| deaths.Any(kv => !_deaths.TryGetValue(kv.Key, out int d) || d != kv.Value);
				if (!changed) {
					foreach (var id in ids) {
						if (!_ghosts.Contains(id)) { changed = true; break; }
					}
				}
				_deaths.Clear();
				foreach (var kv in deaths) _deaths[kv.Key] = kv.Value;
				_allDead = allDead;
				if (changed) {
					_ghosts.Clear();
					foreach (var id in ids) _ghosts.Add(id);
					ReviveUI.Refresh();
				}
				if (allDead) HandleAllDead();
				return;
			}

			if (kind == KIND_REVIVE_REQ) {
				if (!MPSteamworks.IsHost || senderId == MPSteamworks.UserSteamId) return;
				IDType target = reader.GetULong();
				bool hasPos = reader.GetBool();
				Vector3 pos = hasPos ? reader.GetVector3() : Vector3.zero;
				float yaw = hasPos ? reader.GetFloat() : 0f;
				HostHandleRevive(senderId, target, pos, yaw, hasPos);
				return;
			}

			if (kind == KIND_REVIVE) {
				IDType target = reader.GetULong();
				IDType requester = reader.GetULong();
				int price = reader.GetInt();
				bool hasPos = reader.GetBool();
				Vector3 pos = hasPos ? reader.GetVector3() : Vector3.zero;
				float yaw = hasPos ? reader.GetFloat() : 0f;
				ApplyRevive(target, requester, price, pos, yaw, hasPos);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] packet {kind}: {ex}");
		}
	}

	private void BroadcastState() {
		try {
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_STATE);
			var deaths = _deaths.Take(255).ToList();
			writer.Put((byte)deaths.Count);
			foreach (var kv in deaths) {
				writer.Put(kv.Key);
				writer.Put((ushort)Math.Min(kv.Value, ushort.MaxValue));
			}
			writer.Put((byte)(_allDead ? FLAG_ALL_DEAD : 0));
			byte count = (byte)Math.Min(_ghosts.Count, 255);
			writer.Put(count);
			int sent = 0;
			foreach (var id in _ghosts) {
				if (sent++ >= count) break;
				writer.Put(id);
			}
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] broadcast state: {ex}");
		}
	}

	private void HostHandleRevive(IDType requester, IDType target, Vector3 pos, float yaw, bool hasPos) {
		if (_ended || !ReviveAvailable) return;
		if (requester == 0 || !MPSteamworks.Instance.MemberIDs.Contains(requester)) return;
		if (!_ghosts.Contains(target)) return;
		if (_ghosts.Contains(requester)) return; // the dead cannot revive

		// the requester checked its own wallet; it pays on KIND_REVIVE (team wallet or personal)
		int price = PriceFor(target);
		_ghosts.Remove(target);
		RecomputeAllDead();

		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_REVIVE);
		writer.Put(target);
		writer.Put(requester);
		writer.Put(price);
		writer.Put(hasPos);
		if (hasPos) {
			writer.Put(pos);
			writer.Put(yaw);
		}
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);

		ApplyRevive(target, requester, price, pos, yaw, hasPos);
		_dirty = true;
		MPMain.LogInfo($"[GhostSync] revive {target} by {requester} for {price}");
	}

	private void ApplyRevive(IDType target, IDType requester, int price, Vector3 pos, float yaw, bool hasPos) {
		bool wasGhost = _ghosts.Remove(target);
		MPMain.LogInfo($"[GhostSync] apply revive target={target} requester={requester} price={price} hasPos={hasPos} pos={pos} yaw={yaw:0.#} self={target == MPSteamworks.UserSteamId} localSeparate={MassSync.LocalOwnership || _localGhostSeparate} branch: {ShortcutMergeModule.DescribeCurrent()}");
		if (target == MPSteamworks.UserSteamId) {
			bool localSeparate = MassSync.LocalOwnership || _localGhostSeparate;
			bool requesterSeparate = requester != MPSteamworks.UserSteamId && MassSync.Instance.IsSeparate(requester);
			if (hasPos && localSeparate != requesterSeparate) ReloadThenRevive(pos, yaw);
			else LocalRevive(pos, yaw, hasPos);
		}
		// everyone stops treating the revived player as dead at once (door rule, shared mass, ghost camera)
		else if (RPManager.Instance.Players.TryGetValue(target, out var container) && container != null) container.HandleRevive();
		if (requester == MPSteamworks.UserSteamId) {
			if (price > 0) CL_GameManager.AddRoaches(-price);
			MPCore.SystemMessage($"Revived {NameOf(target)} for {price} roaches.",
				UIDisplayType.TipHeader, 5f);
		}
		if (_pendingTarget == target) _pendingTarget = 0;
		if (wasGhost) ReviveUI.Refresh();
	}

	private void AddDeath(IDType id) {
		string key = CoopTeams.KeyOf(id);
		_deaths.TryGetValue(key, out int d);
		_deaths[key] = d + 1;
	}

	/// <summary>The run is over for everyone (all ghosts, waiting or gone).</summary>
	public static bool RunOver => Instance._allDead || Instance._ended;

	private void RecomputeAllDead() {
		bool all = false;
		try {
			var members = MPSteamworks.Instance?.MemberIDs;
			if (members != null && members.Count > 0) {
				all = true;
				foreach (var id in members) {
					if (_ghosts.Contains(id) || _lateJoiners.Contains(id)) continue;
					// finished (score screen) or quit to the menu; a member still loading is not counted as out
					if (_everInRun.Contains(id) && IsOutOfRun(id)) continue;
					all = false;
					break;
				}
				// no ghost left: everyone finished on their own, there is nobody to end the run for
				if (all && _ghosts.Count == 0) all = false;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] all dead check: {ex}");
		}
		if (all == _allDead) return;
		_allDead = all;
		_dirty = true;
		if (all) HandleAllDead();
	}

	private void HandleAllDead() {
		if (_ended) return;
		_ended = true;
		GhostCamera.Stop();
		MPMain.LogInfo("[GhostSync] no living players left in the run, ending it for the ghosts");
		if (MPCore.Instance != null) MPCore.Instance.StartCoroutine(EndRunAfterDelay());
	}

	private IEnumerator EndRunAfterDelay() {
		yield return new WaitForSecondsRealtime(ALL_DEAD_DELAY);
		if (CL_GameManager.runHasEnded || CL_GameManager.gMan == null) yield break;
		try {
			var method = AccessTools.Method(typeof(CL_GameManager), "EndGameSequence");
			if (method != null) {
				CL_GameManager.gMan.StartCoroutine(
					(IEnumerator)method.Invoke(CL_GameManager.gMan, new object[] { false }));
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] end run: {ex}");
		}
	}

	#endregion

	#region[Local revive]

	private void LocalRevive(Vector3 pos, float yaw, bool hasPos) {
		var local = ENT_Player.GetPlayer();
		if (local == null) return;
		if (!_localGhost && !local.IsDead()) return;

		MPMain.LogInfo($"[GhostSync] revive start: {HandsState(local)}");
		// a ghost that revived from a computer: its desktop is still open and holds the hands at the station;
		// Deactivate moves the player to the seat, so it runs before the revive teleport below
		try {
			var computer = OS_Manager.activeComputer;
			if (computer != null) {
				computer.Deactivate();
				MPMain.LogInfo("[GhostSync] revive: closed the computer the player was using");
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive computer: {ex}");
		}
		GhostCamera.Stop();
		var data = _localSave;
		_localSave = null;
		_localGhost = false;
		_localGhostSeparate = false;

		try {
			if (data != null) {
				WipeInventory(data, local);
				data.LoadDataIntoPlayer(local, loadInventory: true, loadPerks: true, loadBuffs: true);
				MPMain.LogInfo($"[GhostSync] revive: save loaded {HandsState(local)} {GameFlags()}");
			}
			else MPMain.LogInfo("[GhostSync] revive: no saved data, nothing loaded");
			if (local.IsDead()) local.Revive();
			MPMain.LogInfo($"[GhostSync] after Revive(): {HandsState(local)}");
			ResetHands(local);
			// what the vanilla disk revive does after Revive(): clear the dead tag, unlock, drop the death view
			local.GetTagger()?.RemoveTag("Dead");
			local.dead = false;
			local.UnLock();
			local.SetGravityMult(1f);
			local.SetGravity(true);
			try {
				CL_UIManager.instance?.SetVignetteTarget("bloodied", 0f);
				if (CL_UIManager.instance != null) AccessTools.Method(typeof(CL_UIManager), "ResetVignettes")?.Invoke(CL_UIManager.instance, null);
			} catch (Exception ex) {
				MPMain.LogError($"[GhostSync] revive vignettes: {ex}");
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] local revive: {ex}");
			try { if (local.IsDead()) local.Revive(); } catch { /* ignore */ }
		}

		try {
			if (hasPos) {
				local.Teleport(pos, Quaternion.Euler(0f, yaw, 0f));
				local.camTransform.localRotation = Quaternion.identity;
			}
			MPMain.LogInfo($"[GhostSync] revive: teleport hasPos={hasPos} pos={pos} {HandsState(local)}");
			local.ResetCameraInterpolation();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive teleport: {ex}");
		}

		ReviveUI.Refresh();
		MPMain.LogInfo($"[GhostSync] local player revived: {HandsState(local)} {GameFlags()} pos={local.transform.position}");
	}

	/// <summary>Original disk wipe rules (CL_SaveManager.LoadSave, disk branch) without a world reload.</summary>
	private static void WipeInventory(ENT_Player.SaveData data, ENT_Player player) {
		var type = CL_SaveManager.SaveState.SaveType.disk;
		// the vanilla wipe runs on a freshly loaded player: drop the death-state pouch contents first, otherwise
		// ProcessWipeInventory would skip savewithdisk items that are still sitting in the pouches
		try {
			var inv = ENT_Player.GetInventory();
			if (inv != null) {
				inv.LoadPouches(
					Array.Empty<Inventory.Pouch.PouchSaveData>(),
					Array.Empty<Inventory.Pouch.PouchSaveData>());
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] clear pouches: {ex}");
		}
		data.pouchInventory ??= Array.Empty<Inventory.Pouch.PouchSaveData>();
		data.pocketInventory ??= Array.Empty<Inventory.Pouch.PouchSaveData>();
		data.perks ??= new List<Perk.PerkSaveData>();
		data.allPerks ??= new List<Perk.PerkSaveData>();
		data.inventory ??= Array.Empty<Item>();

		foreach (var pouch in data.pouchInventory) {
			if (pouch?.items == null) continue;
			pouch.items = data.ProcessWipeInventory(player, pouch.items.ToArray(), type, false).ToList();
		}
		foreach (var pocket in data.pocketInventory) {
			if (pocket?.items == null) continue;
			pocket.items = data.ProcessWipeInventory(player, pocket.items.ToArray(), type, false).ToList();
		}

		bool hasHammer = false;
		foreach (var pouch in data.pouchInventory.Concat(data.pocketInventory)) {
			if (pouch?.items == null) continue;
			foreach (var item in pouch.items) {
				if (item != null && item.HasTag("hammer")) { hasHammer = true; break; }
			}
			if (hasHammer) break;
		}

		data.inventory = data.ProcessWipeInventory(player, data.inventory, type, !hasHammer);
		data.handInventory = new Item[2];

		if (!data.HasPerk("Perk_AnomalousBonds")) {
			foreach (var pouch in data.pouchInventory.Concat(data.pocketInventory)) {
				if (pouch?.items == null) continue;
				for (int i = pouch.items.Count - 1; i >= 0; i--) {
					if (!pouch.items[i].HasTag("savewithdisk")) pouch.items.RemoveAt(i);
				}
			}
		}
	}

	#endregion
}

// A rest chamber hides the world, so the requester's revive point is the chamber exit instead of the station.
[HarmonyPatch(typeof(UT_ChamberLoader), nameof(UT_ChamberLoader.EnterChamber))]
public static class Patch_GhostSync_ChamberEnter {
	private static void Prefix() {
		try {
			var local = ENT_Player.GetPlayer();
			if (local == null) return;
			GhostSync.ChamberExitPosition = local.transform.position;
			GhostSync.ChamberExitYaw = local.transform.eulerAngles.y;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] chamber enter: {ex}");
		}
	}
}

[HarmonyPatch(typeof(UT_ChamberLoader), nameof(UT_ChamberLoader.LeaveChamber))]
public static class Patch_GhostSync_ChamberLeave {
	private static void Postfix() {
		try {
			GhostSync.ChamberExitPosition = null;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] chamber leave: {ex}");
		}
	}
}
