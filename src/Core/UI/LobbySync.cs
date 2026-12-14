using Newtonsoft.Json;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Patch;
using WKMPMod.Team;
using WKMPMod.Util;
using WKMPMod.World;
using static WKMPMod.Core.MPGameModeManager;
using Color = UnityEngine.Color;
using Image = UnityEngine.UI.Image;

namespace WKMPMod.UI;

/// <summary>
/// Pre-run lobby built on the game's own gamemode screen.
/// <para>
/// The Steam lobby survives a run: the host publishes <see cref="MPKeys.LOBBY_PHASE"/> as
/// <c>lobby</c> or <c>run</c>, and the gamemode panel is reused as the lobby (settings + trinkets,
/// PLAY / BACK). Clients see the host's settings and can only toggle their own ready flag.
/// </para>
/// </summary>
public class LobbySync : MonoSingleton<LobbySync> {
	public const string PHASE_LOBBY = "lobby";
	public const string PHASE_RUN = "run";

	private const float POLL_INTERVAL = 0.5f;
	private const float AVATAR_SIZE = 48f;
	private const float AVATAR_GAP = 4f;

	private UI_GamemodeScreen_Panel? _panel;
	private M_Gamemode? _mode;
	private bool _entering;
	private float _nextPoll;

	private GameObject? _avatarRoot;
	private GameObject? _teamButton;
	private readonly Dictionary<ulong, GameObject> _avatars = new();
	private readonly Dictionary<RuleKind, Toggle> _ruleToggles = new();
	private bool _playTextMissingLogged;

	// A client that joined while a run was already in progress waits in the lobby screen and
	// enters the run as a ghost when it presses JOIN RUN.
	private bool _lateJoin;

	/// <summary>The lobby UI is currently open.</summary>
	public static bool UiOpen { get; private set; }

	/// <summary>The panel the lobby is currently attached to.</summary>
	public static UI_GamemodeScreen_Panel? ActivePanel { get; private set; }

	/// <summary>A run ended and the player is on the way back to the lobby.</summary>
	public static bool ReturningToLobby { get; set; }

	/// <summary>True while the lobby is waiting for the run to start.</summary>
	public static bool InLobbyPhase => GetPhase() == PHASE_LOBBY;

	/// <summary>True while the lobby is running.</summary>
	public static bool InRunPhase => GetPhase() == PHASE_RUN;

	/// <summary>The local client joined mid-run and is choosing trinkets in the late-join lobby.</summary>
	public static bool LateJoinPending => Instance != null && Instance._lateJoin;

	/// <summary>Clients cannot change the host's gamemode settings.</summary>
	public static bool IsClientSettingsLocked => UiOpen && MPSteamworks.IsClient && InLobbyPhase;

	#region[Lifecycle]

	protected override void Awake() {
		base.Awake();
		SceneManager.sceneLoaded += HandleSceneLoaded;
		EventBusNet.OnLobbyDataChanged += HandleLobbyDataChanged;
		EventBusNet.OnLobbyHostChanged += HandleLobbyHostChanged;
		EventBusNet.OnLobbyMemberJoined += HandleLobbyMemberJoined;
		EventBusNet.OnLobbyMemberLeave += HandleLobbyMemberLeft;
		EventBusNet.OnMemberDataChanged += HandleMemberDataChanged;
	}

	private void Update() {
		if (!MPCore.IsInLobby) {
			if (UiOpen) CloseUi();
			UI_LobbyJoinButton.ReleaseLobbyList();
			ReturningToLobby = false;
			_lateJoin = false;
			return;
		}

		if (ReturningToLobby && !UiOpen && !_entering
			&& SceneManager.GetActiveScene().name == "Main-Menu" && InLobbyPhase) {
			StartCoroutine(OpenLobbyFromData());
		}

		// a kicked client leaves from the run too, not only from the lobby screen
		CheckKicked();

		if (!UiOpen) return;

		// the panel is destroyed together with the main-menu scene
		if (_panel == null || _panel.gameObject == null) {
			CloseUi();
			return;
		}

		if (Time.unscaledTime < _nextPoll) return;
		_nextPoll = Time.unscaledTime + POLL_INTERVAL;

		if (InRunPhase) {
			if (!_lateJoin) {
				CloseUi();
				return;
			}
		} else if (_lateJoin) {
			// the run ended before this client entered it; the screen becomes a normal lobby
			_lateJoin = false;
		}

		RefreshAvatars();
		RefreshTeamButtons();
		HideMultiPlay(_panel, true);
		UpdatePlayButton();
		RefreshRuleRows();
	}

	#endregion

	#region[Phase helpers]

	/// <summary>Reads the phase straight from Steam so it is correct before the local data cache updates.</summary>
	public static string GetPhase() {
		try {
			var steamworks = MPSteamworks.Instance;
			if (steamworks == null || !steamworks.IsInLobby) return "";
			string phase = steamworks._currentLobby.GetData(MPKeys.LOBBY_PHASE);
			if (!string.IsNullOrEmpty(phase)) return phase;
			if (steamworks.LobbyData != null
				&& steamworks.LobbyData.TryGetValue(MPKeys.LOBBY_PHASE, out var cached)
				&& !string.IsNullOrEmpty(cached)) return cached;
			return PHASE_LOBBY;
		} catch {
			return "";
		}
	}

	#endregion

	#region[Entry points]

	/// <summary>Host created the Steam lobby: keep the open gamemode panel and turn it into the lobby.</summary>
	public void HostOpenLobby(UI_GamemodeScreen_Panel panel) {
		if (!MPSteamworks.IsHost || panel == null) return;

		_mode = panel.GetGamemode();
		if (_mode == null) {
			MPMain.LogError("[LobbySync] host gamemode is null");
			return;
		}

		MPSteamworks.Instance.SetLobbyData(MPKeys.LOBBY_PHASE, PHASE_LOBBY);
		UiOpen = true;
		ActivePanel = panel;
		_panel = panel;
		ReturningToLobby = false;

		PublishHostSettings(_mode);
		AttachPanel(panel);
	}

	/// <summary>Client joined the Steam lobby: open the same panel the host is looking at.</summary>
	public void ClientEnterLobby() {
		if (MPSteamworks.IsHost || UiOpen || _entering) return;
		// Joined mid-run: show the lobby first, then enter as a ghost from PLAY.
		_lateJoin = InRunPhase;
		// tell the host this member is not living yet, or the all-dead check never fires
		if (_lateJoin) GhostSync.NotifyLateJoinLobby();
		StartCoroutine(OpenLobbyFromData());
	}

	/// <summary>Host called LoadMainMenu: publish the lobby phase before the scene changes.</summary>
	/// <summary>
	/// Host leaves the run while others still play it: transfer the lobby to the lowest-id member that is still in the
	/// run. Returns true when the lobby was handed off (the phase stays "run").
	/// </summary>
	public bool HandOffHostIfOthersPlay() {
		try {
			ulong next = 0;
			foreach (var id in MPSteamworks.Instance.MemberIDs) {
				if (id == MPSteamworks.UserSteamId) continue;
				if (MPSteamworks.Instance.GetMemberData(id, WKMPMod.World.GhostSync.MEMBER_IN_RUN) != "1") continue;
				if (next == 0 || id < next) next = id;
			}
			if (next == 0) return false;
			MPSteamworks.Instance.SetLobbyHost(next);
			MPMain.LogInfo($"[LobbySync] left the run, host handed to {next}");
			return true;
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] hand off host: {ex}");
			return false;
		}
	}

	public void PrepareReturnToLobby() {
		if (!MPSteamworks.IsHost) return;
		try {
			var mode = _mode;
			if (mode == null) {
				var current = CL_GameManager.gamemode;
				if (current != null) mode = current;
			}
			if (mode != null) PublishHostSettings(mode);
			MPSteamworks.Instance.SetLobbyData(MPKeys.LOBBY_PHASE, PHASE_LOBBY);
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] prepare return: {ex}");
		}
	}

	private IEnumerator OpenLobbyFromData() {
		if (_entering) yield break;
		_entering = true;
		try {
			for (int i = 0; i < 40; i++) {
				if (!MPCore.IsInLobby || UiOpen) yield break;
				string phase = GetPhase();
				if (phase == PHASE_RUN && !_lateJoin) yield break;

				string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.GAMEMODE_JSON);
				if (!string.IsNullOrEmpty(raw)
					&& TryParseData(raw, out var data)
					&& TryGetGameMode(data.gamemodeName, out var mode)) {
					// one frame so UI_Manager has rebuilt the main menu after a scene load
					yield return null;
					OpenUi(mode, data);
					yield break;
				}

				MPSteamworks.Instance.RefreshLobbyData();
				yield return new WaitForSecondsRealtime(0.5f);
			}
			MPMain.LogWarning("[LobbySync] lobby data did not arrive");
		} finally {
			_entering = false;
		}
	}

	private void OpenUi(M_Gamemode mode, GameModeData data) {
		_mode = mode;
		OpenOriginalPlayMenu();

		var screen = UI_GamemodeScreen.instance;
		if (screen == null) {
			MPMain.LogError("[LobbySync] gamemode screen is null");
			return;
		}

		screen.Initialize(mode);
		if (!screen.activePanels.TryGetValue(mode.gamemodePanel.id, out var panel)) {
			MPMain.LogError("[LobbySync] gamemode panel was not created");
			return;
		}

		UiOpen = true;
		ActivePanel = panel;
		_panel = panel;

		if (!MPSteamworks.IsHost) ApplyHostSettings(data);
		try {
			MPSteamworks.Instance.SetMemberData(MPKeys.READY, _lateJoin ? "1" : "0");
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] reset ready: {ex}");
		}
		AttachPanel(panel);
		if (!MPSteamworks.IsHost) RefreshSettingsUi();
		ReturningToLobby = false;
	}

	private void AttachPanel(UI_GamemodeScreen_Panel panel) {
		_panel = panel;
		_mode = panel.GetGamemode() ?? _mode;

		// the lobby is the new-game page with Settings + Trinkets
		panel.newGameSettingsPanel.SetActive(true);
		panel.gamemodeInfoPanel.SetActive(false);
		panel.ModeSetup();

		BuildAvatarRow(panel);
		UpdatePlayButton();
	}

	#endregion

	#region[PLAY / BACK]

	/// <summary>PLAY was pressed in the lobby panel.</summary>
	public void HandlePlay() {
		if (!UiOpen) return;
		// a client promoted to host while still in the late-join lobby still has to enter the run
		if (_lateJoin) JoinRunAsGhost();
		else if (MPSteamworks.IsHost) HostPressed();
		else ToggleReady();
	}

	/// <summary>BACK was pressed in the lobby panel.</summary>
	public void HandleBack() {
		if (!UiOpen || _leaveConfirmOpen) return;
		// BACK and Esc (the vanilla UI_CloseButtonOnBack clicks BACK) ask before leaving the lobby
		var manager = CL_OverlayUIManager.instance?.messageManager;
		if (manager == null) {
			LeaveLobby();
			return;
		}
		_leaveConfirmOpen = true;
		manager.CreateMessage(new Message_Manager.Message_Packet {
			type = "default",
			message = Localization.Get("LobbySync.LeaveConfirm"),
			closeText = Localization.Get("LobbySync.Stay"),
			aText = Localization.Get("LobbySync.Leave"),
			screenPos = Vector2.zero,
			closeFunction = () => _leaveConfirmOpen = false,
			optionAFunction = () => {
				_leaveConfirmOpen = false;
				LeaveLobby();
			}
		});
	}

	private bool _leaveConfirmOpen;

	private void ToggleReady() {
		bool ready = MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MPKeys.READY) == "1";
		MPSteamworks.Instance.SetMemberData(MPKeys.READY, ready ? "0" : "1");
		UpdatePlayButton();
		RefreshAvatars();
	}

	private (int ready, int total) ClientReadyCount() {
		int ready = 0, total = 0;
		foreach (var member in MPSteamworks.Instance.Members) {
			if (member.Id == 0 || member.Id == MPSteamworks.UserSteamId) continue;
			total++;
			if (IsReady(member.Id.Value)) ready++;
		}
		return (ready, total);
	}

	/// <summary>
	/// Host press. While some client is not ready the button is grey and a press removes the host's own readiness.
	/// When every client is ready the button reads READY: the press confirms the host and starts the run.
	/// </summary>
	private void HostPressed() {
		var (ready, total) = ClientReadyCount();
		if (total > 0 && ready != total) return;   // others are not ready yet: the button is grey
		if (total > 0 && !IsReady(MPSteamworks.UserSteamId)) {
			// READY step: the host confirms itself like every player does
			MPSteamworks.Instance.SetMemberData(MPKeys.READY, "1");
			UpdatePlayButton();
			RefreshAvatars();
			return;
		}
		HostStartRun();                             // PLAY step (or alone in the lobby)
	}

	/// <summary>Everybody else is ready and, when there are others, the host has confirmed too.</summary>
	private bool CanStartRun() {
		var (ready, total) = ClientReadyCount();
		return ready == total && (total == 0 || IsReady(MPSteamworks.UserSteamId));
	}

	private (int ready, int total) ReadyCount() {
		int ready = 0, total = 0;
		foreach (var member in MPSteamworks.Instance.Members) {
			if (member.Id == 0) continue;
			total++;
			if (IsReady(member.Id.Value)) ready++;
		}
		return (ready, total);
	}

	private void HostStartRun() {
		if (!MPSteamworks.IsHost || !InLobbyPhase || !CanStartRun()) return;

		var mode = _panel?.GetGamemode() ?? _mode;
		if (mode == null) return;

		int seed = UnityEngine.Random.Range(1, int.MaxValue);
		var data = BuildData(mode, seed);
		try {
			MPSteamworks.Instance.SetLobbyData(MPKeys.GAMEMODE_JSON, JsonConvert.SerializeObject(data));
			MPSteamworks.Instance.SetLobbyData(MPKeys.LOBBY_PHASE, PHASE_RUN);
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] publish run: {ex}");
			return;
		}

		UiOpen = false;
		ActivePanel = null;
		_panel = null;
		// a new run starts with an empty shared wallet; the starting banks are added on scene load
		try {
			CL_GameManager.SetRoaches(0);
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] reset wallet: {ex}");
		}
		MPMain.LogInfo($"[LobbySync] host starts run with seed {seed}");
		MPGameModeManager.LoadGameMode(data);
	}

	/// <summary>Late join: load the running seed and enter the run as a ghost.</summary>
	private void JoinRunAsGhost() {
		if (!_lateJoin) return;
		string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.GAMEMODE_JSON);
		if (!TryParseData(raw, out var data) || data.seed == null) {
			MPCore.SystemMessage(Localization.Get("LobbySync.RunNotReady"), UI_Manager.UIDisplayType.TipHeader, 3f);
			return;
		}

		_lateJoin = false;
		CloseUi();
		GhostSync.PendingLateJoin = true;
		try {
			MPSteamworks.Instance.SetMemberData(MPKeys.READY, "1");
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] late join ready: {ex}");
		}
		MPMain.LogInfo("[LobbySync] late join: loading the run as a ghost");
		// a promoted host must not reset the running seed epochs
		MPGameModeManager.LoadGameMode(data, resetEpochs: false);
		StartCoroutine(ApplyJoinCommand());
	}

	/// <summary>Same host-configured join command a regular mid-lobby client runs after the world loads.</summary>
	private IEnumerator ApplyJoinCommand() {
		yield return new WaitUntil(() => WorldLoader.isLoaded == true || !MPCore.IsInLobby
			|| SceneManager.GetActiveScene().name == "Main-Menu");
		if (!MPCore.IsInLobby || SceneManager.GetActiveScene().name == "Main-Menu") yield break;
		string cmd;
		try {
			cmd = MPSteamworks.Instance._currentLobby.GetData(MPKeys.JOIN_COMMAND);
		} catch {
			yield break;
		}
		if (!string.IsNullOrEmpty(cmd)) Patch_CommandConsole.ExecuteCommandForcefully(cmd);
		// the host sent its snapshots when the P2P link opened, before this client had a world
		try {
			SceneItemModule.Instance.ChangeTeam();
			EnemySyncModule.Instance.SendSnapshotRequest();
			ClimbableSyncModule.Instance.SendChunkRequest();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] late join resync: {ex}");
		}
	}

	private void LeaveLobby() {
		ReturningToLobby = false;
		_lateJoin = false;
		CloseUi();

		var screen = UI_GamemodeScreen.instance;
		try {
			MPCore.Instance?.ResetStateVariables();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] leave: {ex}");
		}
		UI_LobbyJoinButton.ReleaseLobbyList();
		try {
			screen?.CloseWindow();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] close window: {ex}");
		}
	}

	private void CloseUi() {
		HideMultiPlay(_panel, false);
		_leaveConfirmOpen = false;
		_cardRow = null;
		// the status text is a child of the PLAY button, which outlives the lobby
		if (_statusLine != null) Destroy(_statusLine.gameObject);
		_statusLine = null;
		_playImageColor = null;
		_playTextColor = null;
		UiOpen = false;
		ActivePanel = null;
		_panel = null;
		_avatars.Clear();
		if (_avatarRoot != null) Destroy(_avatarRoot);
		_avatarRoot = null;
		if (_teamButton != null) Destroy(_teamButton);
		_teamButton = null;
		RestoreSettingsScroll();
	}

	#endregion

	#region[Settings]

	private static GameModeData BuildData(M_Gamemode mode, int? seed) {
		var save = StatManager.saveData.GetGameMode(mode.gamemodeName);
		return new GameModeData {
			gamemodeName = mode.gamemodeName,
			gameModeObjectName = mode.ToString(),
			activeTrinkets = save?.activeTrinkets != null ? new List<string>(save.activeTrinkets) : new List<string>(),
			activeSettings = save?.activeSettings != null ? new List<string>(save.activeSettings) : new List<string>(),
			// trinkets and bindings are personal in co-op; the host must not overwrite clients
			needBindSync = false,
			seed = seed,
			// fixed at run start so late joiners don't change enemy counts mid-run for everyone
			players = MPSteamworks.Instance != null ? Math.Max(1, MPSteamworks.Instance.MemberIDs.Count) : 1
		};
	}

	/// <summary>Host publishes the current settings so clients can mirror the panel.</summary>
	public void PublishHostSettings(M_Gamemode? mode = null) {
		if (!MPSteamworks.IsHost) return;
		mode ??= _panel?.GetGamemode() ?? _mode;
		if (mode == null) return;
		try {
			var data = BuildData(mode, null);
			MPSteamworks.Instance.SetLobbyData(MPKeys.GAMEMODE_JSON, JsonConvert.SerializeObject(data));
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] publish settings: {ex}");
		}
	}

	private static bool TryParseData(string raw, out GameModeData data) {
		data = null;
		try {
			data = JsonConvert.DeserializeObject<GameModeData>(raw);
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] parse gamemode: {ex.Message}");
		}
		return data != null;
	}

	private static void ApplyHostSettings(GameModeData data) {
		if (data == null) return;
		var save = StatManager.saveData.GetGameMode(data.gamemodeName);
		if (save == null) return;
		save.activeSettings = data.activeSettings != null
			? new List<string>(data.activeSettings)
			: new List<string>();
	}

	private void ApplyHostSettingsFromLobby() {
		if (MPSteamworks.IsHost || !UiOpen || _panel == null) return;
		string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.GAMEMODE_JSON);
		if (!TryParseData(raw, out var data)) return;
		ApplyHostSettings(data);
		_panel.ModeSetup();
		RefreshSettingsUi();
		UpdatePlayButton();
	}

	/// <summary>
	/// Vanilla refresh after a setting changes (what UI_GamemodeSetting.ToggleSetting does): reloads the trinket
	/// picker, so Iron Knuckle from the host locks and clears the client's trinkets too.
	/// </summary>
	private void RefreshSettingsUi() {
		try {
			SettingsManager.RefreshSettings();
			UI_GamemodeScreen.instance?.RefreshCurrentGamemode();
			HideMultiPlay(_panel, true);
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] refresh settings ui: {ex}");
		}
	}

	#endregion

	#region[UI state]

	private void UpdatePlayButton() {
		if (_panel == null) return;
		RefreshRuleRows();

		var play = FindPlayButton(_panel);
		EnsureStatusLine(play);
		if (_lateJoin) {
			SetPlayText(play, Localization.Get("LobbySync.JoinRun"));
			SetPlayLook(play, PlayLook.Normal);
		} else if (MPSteamworks.IsHost) {
			UpdateHostButton(play);
		} else {
			bool self = IsReady(MPSteamworks.UserSteamId);
			SetPlayText(play, self
				? Localization.Get("LobbySync.CancelReady")
				: Localization.Get("LobbySync.Ready"));
			SetPlayLook(play, self ? PlayLook.Ready : PlayLook.Normal);
		}
	}

	/// <summary>
	/// Host button: grey "PLAYERS NOT READY (ready/total)" while someone is not ready (the count includes the host);
	/// highlighted READY once everybody else is ready; highlighted PLAY once the host is ready too. Alone, PLAY at once.
	/// A host that confirmed readiness loses it again when a player un-readies.
	/// </summary>
	private void UpdateHostButton(Button? play) {
		var (othersReady, othersTotal) = ClientReadyCount();
		bool othersAll = othersReady == othersTotal;
		bool self = IsReady(MPSteamworks.UserSteamId);
		if (!othersAll && self) {
			MPSteamworks.Instance.SetMemberData(MPKeys.READY, "0");
			self = false;
		}
		if (othersTotal == 0) {
			SetPlayText(play, Localization.Get("LobbySync.Play"));
			SetPlayLook(play, PlayLook.Attention);
		} else if (!othersAll) {
			var (ready, total) = ReadyCount();
			SetPlayText(play, Localization.Get("LobbySync.PlayersNotReady", ready, total));
			SetPlayLook(play, PlayLook.Dimmed);
		} else if (!self) {
			SetPlayText(play, Localization.Get("LobbySync.Ready"));
			SetPlayLook(play, PlayLook.Attention);
		} else {
			SetPlayText(play, Localization.Get("LobbySync.Play"));
			SetPlayLook(play, PlayLook.Attention);
		}
	}

	private Color? _playImageColor;
	private Color? _playTextColor;

	private enum PlayLook {
		Dimmed,     // waiting for the others: grey
		Normal,     // an action is available
		Attention,  // the host can act now: warm highlight
		Ready,      // the player is ready: green
	}

	/// <summary>The button stays clickable in every state; only its colours tell what a press does.</summary>
	private void SetPlayLook(Button? play, PlayLook look) {
		if (play != null) play.interactable = true;
		var image = play != null ? play.targetGraphic as Image : null;
		if (image != null) {
			_playImageColor ??= image.color;
			var c = _playImageColor.Value;
			image.color = look switch {
				PlayLook.Dimmed => new Color(c.r * 0.35f, c.g * 0.35f, c.b * 0.35f, c.a),
				PlayLook.Attention => Color.Lerp(c, new Color(1f, 0.82f, 0.3f, c.a), 0.55f),
				PlayLook.Ready => Color.Lerp(c, new Color(0.4f, 1f, 0.5f, c.a), 0.55f),
				_ => c,
			};
		}
		var text = _panel?.playText;
		if (text != null) {
			_playTextColor ??= text.color;
			var c = _playTextColor.Value;
			text.color = look == PlayLook.Dimmed ? new Color(0.45f, 0.45f, 0.45f, c.a) : c;
		}
	}

	#region[Host rules shown in the lobby]

	private enum RuleKind { Pvp, Cheats, BindSync, Mode, MaxPlayers, Visibility, RevivePrice }

	// rows with more than two values: a click steps to the next value, the title shows the current one
	private static bool IsCycle(RuleKind kind) => kind >= RuleKind.Mode && kind != RuleKind.RevivePrice;
	private readonly Dictionary<RuleKind, (TMP_Text? title, string key)> _ruleTitles = new();
	private static readonly string[] VISIBILITIES = { "public", "friends", "private" };
	// revive slider: steps 0..10 are 0..50 roaches per death (0 = free), the last step turns revives off
	private const int REVIVE_STEP = 5;
	private const int REVIVE_OFF_STEP = 11;
	private Slider? _reviveSlider;
	private TMP_Text? _reviveLabel;

	/// <summary>Writes the play label to the panel and to the text of the button the player sees.</summary>
	private void SetPlayText(Button? play, string text) {
		if (_panel == null) return;
		if (_panel.playText != null) SetFittingText(_panel.playText, text);
		var label = play != null ? play.GetComponentInChildren<TMP_Text>(true) : null;
		if (label != null) SetFittingText(label, text);
		if (play == null && !_playTextMissingLogged) {
			_playTextMissingLogged = true;
			MPMain.LogWarning("[LobbySync] play button not found at Pages/Gamemode_NewGame_Screen/Tab Selection Hor/Play");
		}
	}

	/// <summary>
	/// Adds the host rules the vanilla settings page does not show: PvP, cheats and binding sync. Each row is a copy of the
	/// game's own setting row, so it looks the same; the copy keeps only its title, description and toggle.
	/// </summary>
	public void BuildRuleRows(UI_GamemodeScreen_Panel panel) {
		if (!UiOpen || panel == null || panel.settingRoot == null) return;
		var old = new List<GameObject>();
		foreach (Transform child in panel.settingRoot) {
			if (child.name.StartsWith("MP Rule - ", StringComparison.Ordinal)) old.Add(child.gameObject);
		}
		foreach (var row in old) DestroyImmediate(row);
		_ruleToggles.Clear();
		_ruleTitles.Clear();
		try {
			// the game's row prefab: a gamemode without settings has no row of its own to copy
			var template = panel.gamemodeSettingAsset != null ? panel.gamemodeSettingAsset : FindRowPrefab();
			if (template == null) {
				MPMain.LogWarning("[LobbySync] no setting row prefab for the lobby rules");
				return;
			}
			AddRuleRow(panel, template, "PvP", RuleKind.Pvp, "LobbySync.RulePvp", "LobbySync.RulePvpDesc");
			AddRuleRow(panel, template, "Cheats", RuleKind.Cheats, "LobbySync.RuleCheats", "LobbySync.RuleCheatsDesc");
			AddRuleRow(panel, template, "BindSync", RuleKind.BindSync, "LobbySync.RuleBindSync", "LobbySync.RuleBindSyncDesc");
			AddRuleRow(panel, template, "Mode", RuleKind.Mode, "LobbySync.RuleMode", "LobbySync.RuleModeDesc");
			AddRuleRow(panel, template, "MaxPlayers", RuleKind.MaxPlayers, "LobbySync.RuleMaxPlayers", "LobbySync.RuleMaxPlayersDesc");
			AddRuleRow(panel, template, "Visibility", RuleKind.Visibility, "LobbySync.RuleVisibility", "LobbySync.RuleVisibilityDesc");
			AddReviveSlider(panel);
			EnsureSettingsScroll(panel);
			RefreshRuleRows();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] lobby rules: {ex}");
		}
	}

	/// <summary>A setting row prefab from the loaded assets, for a panel that has none assigned.</summary>
	private static UI_GamemodeSetting? FindRowPrefab() {
		foreach (var row in Resources.FindObjectsOfTypeAll<UI_GamemodeSetting>()) {
			if (row != null && !row.gameObject.scene.IsValid()) return row;
		}
		return null;
	}

	private void AddRuleRow(UI_GamemodeScreen_Panel panel, UI_GamemodeSetting template, string name, RuleKind kind,
		string titleKey, string descKey) {
		var row = Instantiate(template.gameObject, panel.settingRoot, false);
		row.name = "MP Rule - " + name;
		row.SetActive(true);
		var setting = row.GetComponent<UI_GamemodeSetting>();
		if (setting == null) return;
		var toggle = setting.toggle;
		var title = setting.titleText;
		var description = setting.descriptionText;
		if (setting.lockObject != null) setting.lockObject.SetActive(false);
		if (setting.unlockHint != null) setting.unlockHint.gameObject.SetActive(false);
		// the game's setting logic would act on the copy otherwise
		DestroyImmediate(setting);
		if (title != null) title.text = Localization.Get(titleKey);
		if (description != null) description.text = Localization.Get(descKey);
		if (toggle == null) return;
		toggle.onValueChanged.RemoveAllListeners();
		toggle.onValueChanged.AddListener(value => OnRuleToggled(kind, value));
		toggle.SetIsOnWithoutNotify(false);
		_ruleToggles[kind] = toggle;
		_ruleTitles[kind] = (title, titleKey);
		// mod rows are lower than the game's: ten rows have to share the box
		var rect = (RectTransform)row.transform;
		float height = rect.rect.height > 1f ? rect.rect.height : rect.sizeDelta.y;
		if (height > 1f) {
			var element = row.GetComponent<LayoutElement>() ?? row.AddComponent<LayoutElement>();
			element.preferredHeight = element.minHeight = height * ROW_SCALE;
			rect.sizeDelta = new Vector2(rect.sizeDelta.x, height * ROW_SCALE);
		}
	}

	/// <summary>Shows the current rule values; clients see the host's values and cannot change them.</summary>
	private void RefreshRuleRows() {
		if (_ruleToggles.Count == 0) return;
		SetRuleToggle(RuleKind.Pvp, TeamRuleManager.GetRule(MPKeys.DEFAULT_TEAM, MPKeys.DEFAULT_TEAM, RuleType.Pvp));
		SetRuleToggle(RuleKind.Cheats, MPCore.IsAllowCheats);
		SetRuleToggle(RuleKind.BindSync, CurrentBindSync());
		RefreshReviveSlider();
		foreach (var kv in _ruleTitles) {
			if (!IsCycle(kv.Key) || kv.Value.title == null) continue;
			string text = Localization.Get(kv.Value.key, CycleValueText(kv.Key));
			if (kv.Value.title.text != text) kv.Value.title.text = text;
		}
		foreach (var toggle in _ruleToggles.Values) {
			if (toggle != null) toggle.interactable = MPSteamworks.IsHost;
		}
	}

	private void SetRuleToggle(RuleKind kind, bool value) {
		if (_ruleToggles.TryGetValue(kind, out var toggle) && toggle != null && toggle.isOn != value)
			toggle.SetIsOnWithoutNotify(value);
	}

	/// <summary>The binding sync flag of the run: the host's config, or the value the host published.</summary>
	private static bool CurrentBindSync() {
		if (MPSteamworks.IsHost) return MPConfig.BindSync;
		string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.GAMEMODE_JSON);
		return TryParseData(raw, out var data) && data.needBindSync;
	}

	/// <summary>A host switch: the same change the console command makes, then the rest of the lobby follows.</summary>
	private void OnRuleToggled(RuleKind kind, bool value) {
		if (!UiOpen || !MPSteamworks.IsHost) {
			RefreshRuleRows();
			return;
		}
		try {
			switch (kind) {
				case RuleKind.Mode:
					OnModeClicked();
					break;
				case RuleKind.MaxPlayers:
					OnMaxPlayersClicked();
					break;
				case RuleKind.Visibility: {
					string next = VISIBILITIES[(Array.IndexOf(VISIBILITIES, CurrentVisibility()) + 1) % VISIBILITIES.Length];
					if (MPSteamworks.Instance.ApplyVisibility(next)) {
						MPSteamworks.Instance.SetLobbyData(MPKeys.LOBBY_VISIBILITY, next);
						MPConfig.LobbyVisibility = next;
					}
					break;
				}

				case RuleKind.Pvp:
					MPCore.Instance.SetPvp(new[] { value.ToString() });
					break;
				case RuleKind.Cheats:
					MPCore.Instance.SetAllowCheatsFromUi(value);
					break;
				case RuleKind.BindSync:
					MPConfig.BindSync = value;
					PublishHostSettings();
					break;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] lobby rule {kind}: {ex}");
		}
		RefreshRuleRows();
		// a stepping row keeps its box empty: the value is in the title
		if (IsCycle(kind) && _ruleToggles.TryGetValue(kind, out var cycled) && cycled != null) cycled.SetIsOnWithoutNotify(false);
	}

	private static string CurrentVisibility() {
		try {
			string raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.LOBBY_VISIBILITY);
			return Array.IndexOf(VISIBILITIES, raw) >= 0 ? raw : "public";
		} catch {
			return "public";
		}
	}

	/// <summary>The current value of a stepping row, as its title shows it.</summary>
	private string CycleValueText(RuleKind kind) {
		switch (kind) {
			case RuleKind.Mode:
				return Localization.Get(CurrentModeIsTeams() ? "LobbySync.ValueTeams" : "LobbySync.ValueSolo");
			case RuleKind.MaxPlayers:
				return CurrentMaxPlayers().ToString();
			case RuleKind.Visibility:
				return Localization.Get("LobbySync.Value_" + CurrentVisibility());
			default:
				return "";
		}
	}

	#region[Revive price slider]

	/// <summary>A slider row (a copy of the game's mouse sensitivity row) for the revive price per team death.</summary>
	private void AddReviveSlider(UI_GamemodeScreen_Panel panel) {
		_reviveSlider = null;
		_reviveLabel = null;
		try {
			var template = FindTemplate("Slider - Mouse Sensitivity X");
			if (template == null) {
				MPMain.LogWarning("[LobbySync] slider template not found; no revive price row");
				return;
			}
			var row = Instantiate(template.gameObject, panel.settingRoot, false);
			row.name = "MP Rule - RevivePrice";   // BuildRuleRows removes it with the other mod rows
			row.SetActive(true);
			foreach (var behaviour in row.GetComponentsInChildren<MonoBehaviour>(true)) {
				if (behaviour == null) continue;
				string typeName = behaviour.GetType().Name;
				// the game's binders would write the mouse sensitivity
				if (typeName == "SliderSettingBinder" || typeName == "TextSettingsBinder"
					|| typeName == "SubmitSlider" || typeName == "DisableOnConsole") {
					DestroyImmediate(behaviour);
				}
			}
			var valueText = row.transform.Find("Value (1)");
			if (valueText != null) Destroy(valueText.gameObject);
			_reviveLabel = row.GetComponent<TMP_Text>();

			var sliderTransform = row.transform.Find("Slider");
			if (sliderTransform == null) return;
			var slider = sliderTransform.GetComponent<Slider>() ?? sliderTransform.gameObject.AddComponent<Slider>();
			slider.fillRect = sliderTransform.Find("Fill Area/Fill") as RectTransform;
			slider.handleRect = sliderTransform.Find("Handle Slide Area/Handle") as RectTransform;
			slider.targetGraphic = slider.handleRect?.GetComponent<Image>();
			slider.direction = Slider.Direction.LeftToRight;
			slider.minValue = 0f;
			slider.maxValue = REVIVE_OFF_STEP;
			slider.wholeNumbers = true;
			slider.onValueChanged.RemoveAllListeners();
			slider.onValueChanged.AddListener(OnReviveSliderChanged);
			_reviveSlider = slider;
			RefreshReviveSlider();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] revive slider: {ex}");
		}
	}

	private static int PriceToStep(int price) =>
		price < 0 ? REVIVE_OFF_STEP : Mathf.Clamp(Mathf.RoundToInt(price / (float)REVIVE_STEP), 0, REVIVE_OFF_STEP - 1);

	private static int StepToPrice(int step) => step >= REVIVE_OFF_STEP ? -1 : step * REVIVE_STEP;

	private void OnReviveSliderChanged(float value) {
		if (!UiOpen || !MPSteamworks.IsHost || !InLobbyPhase) {
			RefreshReviveSlider();
			return;
		}
		int price = StepToPrice(Mathf.RoundToInt(value));
		try {
			MPSteamworks.Instance.SetLobbyData(MPKeys.REVIVE_PRICE, price.ToString());
			MPConfig.RevivePrice = price;
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] revive price: {ex}");
		}
		RefreshReviveSlider(price);
	}

	/// <summary>Shows the host's price; clients see it and cannot move the handle.</summary>
	private void RefreshReviveSlider(int? price = null) {
		int value = price ?? WKMPMod.World.GhostSync.PricePerDeath;
		if (_reviveSlider != null) {
			_reviveSlider.interactable = MPSteamworks.IsHost;
			int step = PriceToStep(value);
			if (Mathf.RoundToInt(_reviveSlider.value) != step) _reviveSlider.SetValueWithoutNotify(step);
		}
		if (_reviveLabel != null) {
			string text = Localization.Get("LobbySync.RuleRevivePrice",
				value < 0 ? Localization.Get("LobbySync.ValueReviveOff")
				: value == 0 ? Localization.Get("LobbySync.ValueFree")
				: Localization.Get("LobbySync.ValuePerDeath", value));
			if (_reviveLabel.text != text) _reviveLabel.text = text;
		}
	}

	#endregion

	#region[Settings list scroll]

	// the mod rows can overflow the settings box: the list scrolls while the lobby is open, and is put back after
	private const float ROW_SCALE = 0.75f;
	private ScrollRect? _addedScroll;
	private RectMask2D? _addedMask;
	private ContentSizeFitter? _addedFitter;
	private RectTransform? _scrollContent;
	private (Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 pos, Vector2 size) _contentRect;

	private void EnsureSettingsScroll(UI_GamemodeScreen_Panel panel) {
		if (_addedScroll != null || panel.settingRoot == null) return;
		var content = panel.settingRoot as RectTransform;
		var viewport = content != null ? content.parent as RectTransform : null;
		if (content == null || viewport == null) return;
		// the game's own scroll view already does it
		if (content.GetComponentInParent<ScrollRect>(true) != null) return;
		try {
			_scrollContent = content;
			_contentRect = (content.anchorMin, content.anchorMax, content.pivot, content.anchoredPosition, content.sizeDelta);
			float top = content.anchoredPosition.y;
			// grow downward from the top edge, as wide as before
			content.anchorMin = new Vector2(content.anchorMin.x, 1f);
			content.anchorMax = new Vector2(content.anchorMax.x, 1f);
			content.pivot = new Vector2(content.pivot.x, 1f);
			if (content.GetComponent<LayoutGroup>() != null && content.GetComponent<ContentSizeFitter>() == null) {
				_addedFitter = content.gameObject.AddComponent<ContentSizeFitter>();
				_addedFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
			}
			if (viewport.GetComponent<RectMask2D>() == null && viewport.GetComponent<Mask>() == null)
				_addedMask = viewport.gameObject.AddComponent<RectMask2D>();
			_addedScroll = viewport.gameObject.AddComponent<ScrollRect>();
			_addedScroll.content = content;
			_addedScroll.viewport = viewport;
			_addedScroll.horizontal = false;
			_addedScroll.vertical = true;
			_addedScroll.movementType = ScrollRect.MovementType.Clamped;
			_addedScroll.scrollSensitivity = 30f;
			_addedScroll.verticalNormalizedPosition = 1f;
			MPMain.LogInfo($"[LobbySync] settings list scrolls (top {top:0.#})");
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] settings scroll: {ex}");
			RestoreSettingsScroll();
		}
	}

	private void RestoreSettingsScroll() {
		if (_addedScroll != null) Destroy(_addedScroll);
		if (_addedMask != null) Destroy(_addedMask);
		if (_addedFitter != null) Destroy(_addedFitter);
		if (_scrollContent != null) {
			_scrollContent.anchorMin = _contentRect.anchorMin;
			_scrollContent.anchorMax = _contentRect.anchorMax;
			_scrollContent.pivot = _contentRect.pivot;
			_scrollContent.anchoredPosition = _contentRect.pos;
			_scrollContent.sizeDelta = _contentRect.size;
		}
		_addedScroll = null;
		_addedMask = null;
		_addedFitter = null;
		_scrollContent = null;
	}

	#endregion

	#endregion

	/// <summary>Sets a label's text; a label too narrow for it shrinks instead of running past its button.</summary>
	private static void SetFittingText(TMP_Text label, string text) {
		if (!label.enableAutoSizing) {
			label.fontSizeMax = label.fontSize;
			label.fontSizeMin = label.fontSize * 0.4f;
			label.enableAutoSizing = true;
		}
		label.textWrappingMode = TextWrappingModes.NoWrap;
		label.text = text;
	}

	private static Button? FindPlayButton(UI_GamemodeScreen_Panel panel) {
		return panel.transform
			.Find("Pages/Gamemode_NewGame_Screen/Tab Selection Hor/Play")
			?.GetComponent<Button>();
	}

	private static TMP_FontAsset? GetPanelFont(UI_GamemodeScreen_Panel panel) {
		return panel.transform
			.Find("Pages/Gamemode_NewGame_Screen/Tab Selection Hor/Back/Text (TMP)")
			?.GetComponent<TMP_Text>()?.font;
	}

	#endregion

	#region[Avatars]

	private const float CARD_WIDTH = 132f;
	private const float CARD_HEIGHT = 86f;   // picture + name; readiness is a dot on the picture
	private const float AVATAR_PX = 58f;   // 10% smaller than 64

	// optimistic UI: the lobby / member data round-trip through Steam takes a moment
	private string? _pendingMode;
	private float _pendingModeTime;
	private string? _pendingTeam;
	private float _pendingTeamTime;
	private const float PENDING_TIMEOUT = 3f;

	/// <summary>
	/// Player list: a vertical column in the top-left corner of the screen. Mode / team buttons sit in the bottom row
	/// next to PLAY / BACK.
	/// </summary>
	private void BuildAvatarRow(UI_GamemodeScreen_Panel panel) {
		var tab = panel.transform.Find("Pages/Gamemode_NewGame_Screen/Tab Selection Hor");
		var canvas = panel.GetComponentInParent<Canvas>()?.rootCanvas;
		if (tab == null || canvas == null) return;

		if (_avatarRoot == null || _avatarRoot.transform.parent != canvas.transform) {
			if (_avatarRoot != null) Destroy(_avatarRoot);
			_avatars.Clear();

			_avatarRoot = new GameObject("MP Lobby Players",
				typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
			_avatarRoot.transform.SetParent(canvas.transform, false);
			_avatarRoot.transform.SetAsLastSibling();
			var rect = (RectTransform)_avatarRoot.transform;
			rect.anchorMin = new Vector2(0f, 1f);
			rect.anchorMax = new Vector2(0f, 1f);
			rect.pivot = new Vector2(0f, 1f);
			rect.anchoredPosition = new Vector2(16f, -16f);

			var column = _avatarRoot.GetComponent<VerticalLayoutGroup>();
			column.spacing = 6f;
			column.childAlignment = TextAnchor.UpperLeft;
			column.childControlWidth = false;
			column.childControlHeight = false;
			column.childForceExpandWidth = false;
			column.childForceExpandHeight = false;
			var fitter = _avatarRoot.GetComponent<ContentSizeFitter>();
			fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
			fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
			_cardRow = _avatarRoot;
		}

		if (_teamButton == null || _teamButton.transform.parent != tab) {
			if (_teamButton != null) Destroy(_teamButton);
			_teamButton = CreateTextButton(tab, "MP Coop Team", OnTeamClicked);
		}

		HideMultiPlay(panel, true);
		RefreshAvatars();
		RefreshTeamButtons();
	}

	private GameObject? _cardRow;
	private TextMeshProUGUI? _statusLine;

	/// <summary>The mod's MULTI PLAY button belongs to the single-player screen, not to the lobby.</summary>
	private static void HideMultiPlay(UI_GamemodeScreen_Panel? panel, bool hide) {
		if (panel == null) return;
		foreach (var path in new[] {
			"Pages/Gamemode_NewGame_Screen/Tab Selection Hor/Multi Play",
			"Pages/Gamemode_Info_Screen/Tab Selection Hor/Multi Play" }) {
			var t = panel.transform.Find(path);
			if (t != null && t.gameObject.activeSelf == hide) t.gameObject.SetActive(!hide);
		}
	}

	/// <summary>A copy of the BACK button with its own click action (the original actions are stripped).</summary>
	private GameObject? CreateTextButton(Transform tab, string name, UnityEngine.Events.UnityAction onClick) {
		try {
			var back = tab.Find("Back");
			if (back == null) return null;
			var go = Instantiate(back.gameObject, tab, false);
			go.name = name;
			foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true)) {
				if (behaviour == null) continue;
				string ns = behaviour.GetType().Namespace ?? "";
				// keep Unity UI and TextMeshPro; drop the game's menu scripts (BACK action, Esc handler)
				if (ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro")) continue;
				DestroyImmediate(behaviour);
			}
			var button = go.GetComponent<Button>() ?? go.AddComponent<Button>();
			button.onClick = new Button.ButtonClickedEvent();
			button.onClick.AddListener(onClick);
			go.transform.SetAsLastSibling();
			return go;
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] button {name}: {ex}");
			return null;
		}
	}

	private void OnModeClicked() {
		if (!MPSteamworks.IsHost || !InLobbyPhase) return;
		bool teams = !CurrentModeIsTeams();
		_pendingMode = teams ? WKMPMod.World.CoopTeams.MODE_TEAMS : WKMPMod.World.CoopTeams.MODE_SOLO;
		_pendingModeTime = Time.unscaledTime;
		WKMPMod.World.CoopTeams.SetMode(teams);
		MPConfig.CoopMode = _pendingMode;
		RefreshTeamButtons();
		RefreshRuleRows();
	}

	private void OnTeamClicked() {
		if (!CurrentModeIsTeams() || !InLobbyPhase) return;
		string team = CurrentOwnTeam();
		int n = int.TryParse(team, out int t) ? t : 0;
		n = (n + 1) % (WKMPMod.World.CoopTeams.MAX_TEAMS + 1);
		_pendingTeam = n == 0 ? "" : n.ToString();
		_pendingTeamTime = Time.unscaledTime;
		MPSteamworks.Instance.SetMemberData(WKMPMod.World.CoopTeams.MEMBER_TEAM,
			n == 0 ? WKMPMod.World.CoopTeams.NO_TEAM : n.ToString());
		RefreshTeamButtons();
		RefreshAvatars();
	}

	private bool CurrentModeIsTeams() {
		if (_pendingMode != null) {
			bool confirmed = (WKMPMod.World.CoopTeams.TeamMode ? WKMPMod.World.CoopTeams.MODE_TEAMS : WKMPMod.World.CoopTeams.MODE_SOLO) == _pendingMode;
			if (confirmed || Time.unscaledTime - _pendingModeTime > PENDING_TIMEOUT) _pendingMode = null;
			else return _pendingMode == WKMPMod.World.CoopTeams.MODE_TEAMS;
		}
		return WKMPMod.World.CoopTeams.TeamMode;
	}

	private string CurrentOwnTeam() {
		if (_pendingTeam != null) {
			bool confirmed = WKMPMod.World.CoopTeams.TeamOf(MPSteamworks.UserSteamId) == _pendingTeam;
			if (confirmed || Time.unscaledTime - _pendingTeamTime > PENDING_TIMEOUT) _pendingTeam = null;
			else return _pendingTeam;
		}
		return WKMPMod.World.CoopTeams.TeamOf(MPSteamworks.UserSteamId);
	}

	private void RefreshTeamButtons() {
		bool teams = CurrentModeIsTeams();
		if (_teamButton != null) {
			if (_teamButton.activeSelf != teams) _teamButton.SetActive(teams);
			string team = CurrentOwnTeam();
			SetButtonText(_teamButton, team == ""
				? Localization.Get("LobbySync.NoTeam")
				: Localization.Get("LobbySync.Team", WKMPMod.World.CoopTeams.ColorName(team)));
			var label = _teamButton.GetComponentInChildren<TMP_Text>(true);
			if (label != null) label.color = WKMPMod.World.CoopTeams.ColorOf(team);
		}
	}

	private static void SetButtonText(GameObject go, string text) {
		var label = go.GetComponentInChildren<TMP_Text>(true);
		if (label != null) label.text = text;
	}

	private void RefreshAvatars() {
		if (_cardRow == null) return;
		var steamworks = MPSteamworks.Instance;
		if (steamworks == null || !steamworks.IsInLobby) return;

		ulong hostId = CurrentHostId();
		var members = steamworks.Members
			.Where(m => m.Id != 0)
			.OrderByDescending(m => m.Id.Value == hostId)
			.ThenBy(m => m.Id.Value)
			.ToList();

		var alive = new HashSet<ulong>(members.Select(m => m.Id.Value));
		foreach (var id in _avatars.Keys.ToList()) {
			if (alive.Contains(id)) continue;
			if (_avatars[id] != null) Destroy(_avatars[id]);
			_avatars.Remove(id);
		}

		var font = _panel != null ? GetPanelFont(_panel) : null;
		bool teams = CurrentModeIsTeams();
		for (int i = 0; i < members.Count; i++) {
			var member = members[i];
			ulong id = member.Id.Value;
			if (!_avatars.TryGetValue(id, out var card) || card == null) {
				card = CreateAvatar(member, font);
				_avatars[id] = card;
			}
			card.transform.SetSiblingIndex(i);

			bool ready = IsReady(id) || members.Count == 1;
			// readiness is the dot on the picture's corner, as Discord shows presence
			var dot = card.transform.Find("Frame/ReadyDot/Fill")?.GetComponent<Image>();
			if (dot != null) dot.color = ready ? READY_COLOR : NOT_READY_COLOR;

			var badge = card.transform.Find("Frame/Badge")?.GetComponent<TMP_Text>();
			if (badge != null) {
				string team = id == MPSteamworks.UserSteamId ? CurrentOwnTeam() : WKMPMod.World.CoopTeams.TeamOf(id);
				var parts = new List<string>();
				if (id == hostId) parts.Add(Localization.Get("LobbySync.BadgeHost"));
				badge.text = string.Join(" ", parts);
				// the team is a colour: the picture's outline and the name
				bool inTeam = teams && team != "";
				var teamColor = WKMPMod.World.CoopTeams.ColorOf(team);
				var frame = card.transform.Find("Frame")?.GetComponent<Image>();
				if (frame != null) frame.color = inTeam ? teamColor : NO_TEAM_COLOR;
				var nameText = card.transform.Find("Name")?.GetComponent<TMP_Text>();
				if (nameText != null) nameText.color = inTeam ? teamColor : Color.white;
			}

			// the host manages the others from their cards
			var actions = card.transform.Find("Actions");
			if (actions != null) {
				bool show = MPSteamworks.IsHost && id != MPSteamworks.UserSteamId;
				if (actions.gameObject.activeSelf != show) actions.gameObject.SetActive(show);
			}
		}

		RefreshStatusLine(members, hostId);
	}

	/// <summary>The status text hangs under the PLAY button, as wide as the button: the action and its reason together.</summary>
	private void EnsureStatusLine(Button? play) {
		if (play == null || _panel == null) return;
		if (_statusLine != null && _statusLine.transform.parent == play.transform) return;
		if (_statusLine != null) Destroy(_statusLine.gameObject);
		_statusLine = NewText("MP Lobby Status", play.transform, GetPanelFont(_panel), 17f, Color.white, TextAlignmentOptions.Top);
		_statusLine.richText = false;
		_statusLine.textWrappingMode = TextWrappingModes.Normal;
		_statusLine.outlineWidth = 0.15f;
		_statusLine.outlineColor = Color.black;
		var rect = (RectTransform)_statusLine.transform;
		rect.anchorMin = new Vector2(0f, 0f);
		rect.anchorMax = new Vector2(1f, 0f);
		rect.pivot = new Vector2(0.5f, 1f);
		rect.anchoredPosition = new Vector2(0f, -10f);
		rect.sizeDelta = new Vector2(0f, 60f);
	}

	/// <summary>What the lobby waits for, in words: who is not ready, or who presses what next.</summary>
	private void RefreshStatusLine(List<Friend> members, ulong hostId) {
		if (_statusLine == null) return;
		string text;
		if (_lateJoin) {
			text = Localization.Get("LobbySync.StatusLateJoin");
		} else if (members.Count <= 1) {
			text = Localization.Get("LobbySync.StatusAlone");
		} else {
			var waiting = members
				.Where(m => m.Id.Value != hostId && !IsReady(m.Id.Value))
				.Select(m => m.Id.Value == MPSteamworks.UserSteamId ? Localization.Get("LobbySync.You") : m.Name)
				.ToList();
			bool host = MPSteamworks.IsHost;
			if (waiting.Count > 0) text = Localization.Get("LobbySync.StatusWaitingFor", string.Join(", ", waiting));
			else if (!IsReady(hostId)) text = Localization.Get(host ? "LobbySync.StatusHostConfirm" : "LobbySync.StatusWaitingHost");
			else text = Localization.Get(host ? "LobbySync.StatusHostCanStart" : "LobbySync.StatusClientAllReady");
		}
		if (_statusLine.text != text) _statusLine.text = text;
	}

	/// <summary>Ready flag: the host is a player too and confirms its readiness like everybody else.</summary>
	private static bool IsReady(ulong id) {
		try {
			return MPSteamworks.Instance.GetMemberData(id, MPKeys.READY) == "1";
		} catch {
			return false;
		}
	}

	/// <summary>
	/// Card: coloured frame (green = ready, red = not ready) around the Steam avatar, a badge with HOST / team on
	/// the picture, the name and the ready status under it.
	/// </summary>
	private GameObject CreateAvatar(Friend friend, TMP_FontAsset? font) {
		var go = new GameObject($"Player_{friend.Id.Value}", typeof(RectTransform), typeof(LayoutElement));
		go.transform.SetParent(_cardRow!.transform, false);
		((RectTransform)go.transform).sizeDelta = new Vector2(CARD_WIDTH, CARD_HEIGHT);
		var element = go.GetComponent<LayoutElement>();
		element.preferredWidth = CARD_WIDTH;
		element.preferredHeight = CARD_HEIGHT;

		var frameGo = new GameObject("Frame", typeof(RectTransform), typeof(Image), typeof(Button));
		frameGo.transform.SetParent(go.transform, false);
		var frameRect = (RectTransform)frameGo.transform;
		// avatar sits in the card's top-left corner: the left margin then equals the top margin (16 px)
		frameRect.anchorMin = frameRect.anchorMax = new Vector2(0f, 1f);
		frameRect.pivot = new Vector2(0f, 1f);
		frameRect.anchoredPosition = Vector2.zero;
		frameRect.sizeDelta = new Vector2(AVATAR_PX, AVATAR_PX);
		var frame = frameGo.GetComponent<Image>();
		frame.color = NO_TEAM_COLOR;
		var button = frameGo.GetComponent<Button>();
		button.targetGraphic = frame;
		button.onClick.AddListener(() => OnAvatarClicked(friend.Id.Value));

		// host actions to the right of the picture, shown by RefreshAvatars for the other players' cards
		var actionsGo = new GameObject("Actions", typeof(RectTransform), typeof(VerticalLayoutGroup));
		actionsGo.transform.SetParent(go.transform, false);
		var actionsRect = (RectTransform)actionsGo.transform;
		actionsRect.anchorMin = actionsRect.anchorMax = new Vector2(0f, 1f);
		actionsRect.pivot = new Vector2(0f, 1f);
		actionsRect.anchoredPosition = new Vector2(AVATAR_PX + 6f, 0f);
		actionsRect.sizeDelta = new Vector2(CARD_WIDTH - AVATAR_PX - 6f, AVATAR_PX);
		var actionsLayout = actionsGo.GetComponent<VerticalLayoutGroup>();
		actionsLayout.spacing = 4f;
		actionsLayout.childControlWidth = actionsLayout.childControlHeight = true;
		actionsLayout.childForceExpandWidth = actionsLayout.childForceExpandHeight = true;
		AddCardAction(actionsGo.transform, font, Localization.Get("LobbySync.ActionHost"), new Color(0.2f, 0.32f, 0.5f, 0.95f),
			() => ConfirmHostAction(friend, "LobbySync.ConfirmTransfer", () => HostTransfer(friend.Id.Value)));
		AddCardAction(actionsGo.transform, font, Localization.Get("LobbySync.ActionKick"), new Color(0.5f, 0.16f, 0.14f, 0.95f),
			() => ConfirmHostAction(friend, "LobbySync.ConfirmKick", () => HostKick(friend.Id.Value)));
		actionsGo.SetActive(false);

		var pictureGo = new GameObject("Picture", typeof(RectTransform), typeof(Image));
		pictureGo.transform.SetParent(frameGo.transform, false);
		var pictureRect = (RectTransform)pictureGo.transform;
		pictureRect.anchorMin = Vector2.zero;
		pictureRect.anchorMax = Vector2.one;
		pictureRect.offsetMin = new Vector2(3f, 3f);   // outline width: the team colour
		pictureRect.offsetMax = new Vector2(-3f, -3f);
		var picture = pictureGo.GetComponent<Image>();
		picture.preserveAspect = false; // the picture fills the frame exactly: equal 2 px border on all sides
		picture.color = new Color(0.12f, 0.12f, 0.12f, 1f);
		StartCoroutine(LoadAvatar(friend, picture));

		var badge = NewText("Badge", frameGo.transform, font, 14f, Color.white, TextAlignmentOptions.TopLeft);
		var badgeRect = (RectTransform)badge.transform;
		badgeRect.anchorMin = Vector2.zero;
		badgeRect.anchorMax = Vector2.one;
		badgeRect.offsetMin = new Vector2(5f, 4f);   // equal left and right inset
		badgeRect.offsetMax = new Vector2(-5f, -4f);
		badge.outlineWidth = 0.15f;
		badge.fontStyle = FontStyles.Bold;
		badge.outlineColor = Color.black;

		// ready dot on the picture's bottom-right corner: a dark ring around a green / red disc
		// pixel art: both discs are drawn on the same 8x8 grid and shown at 16x16 (2x2 per pixel), so the pixels line up
		var ring = NewCircle("ReadyDot", frameGo.transform, new Color(0.08f, 0.08f, 0.09f, 1f), PixelDisc(4f));
		var ringRect = (RectTransform)ring.transform;
		ringRect.anchorMin = ringRect.anchorMax = new Vector2(1f, 0f);
		ringRect.anchoredPosition = new Vector2(-2f, 2f);
		NewCircle("Fill", ring.transform, NOT_READY_COLOR, PixelDisc(2.6f));

		var name = NewText("Name", go.transform, font, 15.3f, Color.white, TextAlignmentOptions.TopLeft);
		PlaceBelow((RectTransform)name.transform, AVATAR_PX + 2f, 24f, CARD_WIDTH);
		name.text = friend.Name;
		name.enableWordWrapping = false;
		name.overflowMode = TextOverflowModes.Overflow; // Ellipsis hid the line: the rect was shorter than the line height

		return go;
	}

	private static readonly Color READY_COLOR = new Color(0.14f, 0.65f, 0.35f, 1f);     // Discord online green
	private static readonly Color NOT_READY_COLOR = new Color(0.95f, 0.25f, 0.26f, 1f); // Discord do-not-disturb red
	private static readonly Color NO_TEAM_COLOR = new Color(0.55f, 0.55f, 0.58f, 1f);

	private const int DOT_GRID = 8;   // texture pixels
	private const int DOT_PX = 16;    // shown size: 2x2 per texture pixel
	private static readonly Dictionary<float, Sprite> _discs = new();

	/// <summary>A hard-edged disc of the given radius on an 8x8 grid, point-filtered (no smoothing).</summary>
	private static Sprite PixelDisc(float radius) {
		if (_discs.TryGetValue(radius, out var cached) && cached != null) return cached;
		var texture = new Texture2D(DOT_GRID, DOT_GRID, TextureFormat.RGBA32, false) {
			filterMode = FilterMode.Point,
			wrapMode = TextureWrapMode.Clamp,
		};
		var pixels = new Color32[DOT_GRID * DOT_GRID];
		float c = DOT_GRID / 2f;
		for (int y = 0; y < DOT_GRID; y++) {
			for (int x = 0; x < DOT_GRID; x++) {
				float dx = x + 0.5f - c, dy = y + 0.5f - c;
				bool inside = dx * dx + dy * dy <= radius * radius;
				pixels[y * DOT_GRID + x] = new Color32(255, 255, 255, (byte)(inside ? 255 : 0));
			}
		}
		texture.SetPixels32(pixels);
		texture.Apply();
		var sprite = Sprite.Create(texture, new Rect(0, 0, DOT_GRID, DOT_GRID), new Vector2(0.5f, 0.5f));
		_discs[radius] = sprite;
		return sprite;
	}

	private static Image NewCircle(string name, Transform parent, Color color, Sprite sprite) {
		var go = new GameObject(name, typeof(RectTransform), typeof(Image));
		go.transform.SetParent(parent, false);
		var image = go.GetComponent<Image>();
		image.sprite = sprite;
		image.color = color;
		image.raycastTarget = false;
		((RectTransform)go.transform).sizeDelta = new Vector2(DOT_PX, DOT_PX);
		return image;
	}

	private static TextMeshProUGUI NewText(string name, Transform parent, TMP_FontAsset? font, float size, Color color, TextAlignmentOptions align) {
		var go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
		go.transform.SetParent(parent, false);
		var text = go.GetComponent<TextMeshProUGUI>();
		if (font != null) text.font = font;
		text.fontSize = size;
		text.color = color;
		text.alignment = align;
		text.raycastTarget = false;
		return text;
	}

	/// <summary>Text under the avatar, <paramref name="top"/> px down from the card top, <paramref name="width"/> px wide from its left edge.</summary>
	private static void PlaceBelow(RectTransform rect, float top, float height, float width) {
		rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
		rect.pivot = new Vector2(0f, 1f);
		rect.anchoredPosition = new Vector2(0f, -top);
		rect.sizeDelta = new Vector2(width, height);
	}

	private IEnumerator LoadAvatar(Friend friend, UnityEngine.UI.Image picture) {
		Task<Steamworks.Data.Image?> task;
		try {
			task = friend.GetMediumAvatarAsync();
		} catch (Exception ex) {
			MPMain.LogWarning($"[LobbySync] avatar request: {ex.Message}");
			yield break;
		}

		while (task != null && !task.IsCompleted) yield return null;
		if (picture == null || task == null) yield break;

		try {
			var result = task.Result;
			if (!result.HasValue) yield break;
			var texture = SteamManager.ConvertSteamIcon(result.Value);
			picture.sprite = Sprite.Create(texture,
				new Rect(0f, 0f, texture.width, texture.height), new Vector2(0.5f, 0.5f));
			picture.enabled = true;
			picture.color = Color.white;
		} catch (Exception ex) {
			MPMain.LogWarning($"[LobbySync] avatar load: {ex.Message}");
		}
	}

	/// <summary>A click on a picture opens the player's Steam profile.</summary>
	private void OnAvatarClicked(ulong playerId) {
		try {
			SteamFriends.OpenUserOverlay(playerId, "steamid");
		} catch (Exception ex) {
			MPMain.LogWarning($"[LobbySync] profile overlay: {ex.Message}");
		}
	}

	/// <summary>One confirm dialog per host action. Cancel is the close button: Esc and the default button do nothing.</summary>
	private void ConfirmHostAction(Friend friend, string bodyKey, Action action) {
		if (!MPSteamworks.IsHost) return;
		var manager = CL_OverlayUIManager.instance?.messageManager;
		if (manager == null) return;
		manager.CreateMessage(new Message_Manager.Message_Packet {
			type = "default",
			message = Localization.Get(bodyKey, friend.Name),
			closeText = Localization.Get("LobbySync.Nevermind"),
			aText = Localization.Get("LobbySync.Confirm"),
			screenPos = Vector2.zero,
			optionAFunction = action
		});
	}

	private static void AddCardAction(Transform parent, TMP_FontAsset? font, string label, Color color, Action onClick) {
		var go = new GameObject("Action " + label, typeof(RectTransform), typeof(Image), typeof(Button));
		go.transform.SetParent(parent, false);
		var image = go.GetComponent<Image>();
		image.color = color;
		var button = go.GetComponent<Button>();
		button.targetGraphic = image;
		button.onClick.AddListener(() => onClick());
		var text = NewText("Label", go.transform, font, 12f, Color.white, TextAlignmentOptions.Center);
		text.fontStyle = FontStyles.Bold;
		text.text = label;
		var rect = (RectTransform)text.transform;
		rect.anchorMin = Vector2.zero;
		rect.anchorMax = Vector2.one;
		rect.offsetMin = rect.offsetMax = Vector2.zero;
	}

	#endregion

	#region[Host management]

	private void HostTransfer(ulong playerId) {
		if (!MPSteamworks.IsHost || playerId == MPSteamworks.UserSteamId) return;
		try {
			MPSteamworks.Instance.SetLobbyHost(playerId);
			MPMain.LogInfo($"[LobbySync] host transferred to {playerId}");
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] transfer host: {ex}");
		}
	}

	private void HostKick(ulong playerId) {
		if (!MPSteamworks.IsHost || playerId == MPSteamworks.UserSteamId) return;
		try {
			var kicked = GetKickedIds();
			if (!kicked.Add(playerId)) return;
			MPSteamworks.Instance.SetLobbyData(MPKeys.KICKED,
				string.Join(",", kicked.Select(id => id.ToString())));
			MPMain.LogInfo($"[LobbySync] kicked {playerId}");
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] kick: {ex}");
		}
	}

	private static HashSet<ulong> GetKickedIds() {
		var result = new HashSet<ulong>();
		try {
			var raw = MPSteamworks.Instance._currentLobby.GetData(MPKeys.KICKED);
			if (string.IsNullOrEmpty(raw)) return result;
			foreach (var part in raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) {
				if (ulong.TryParse(part.Trim(), out var id)) result.Add(id);
			}
		} catch {
			// ignore malformed lobby data
		}
		return result;
	}

	private void CheckKicked() {
		if (MPSteamworks.IsHost || !MPCore.IsInLobby) return;
		if (!GetKickedIds().Contains(MPSteamworks.UserSteamId)) return;
		MPCore.SystemMessage(Localization.Get("LobbySync.Kicked"), UI_Manager.UIDisplayType.TipHeader);
		LeaveLobby();
	}

	#endregion

	#region[Max players slider]

	private void OnMaxPlayersClicked() {
		if (!MPSteamworks.IsHost) return;
		try {
			int members = Mathf.Max(2, MPSteamworks.Instance.Members.Count);
			int next = CurrentMaxPlayers() + 1;
			if (next > 8 || next < members) next = members;
			MPSteamworks.Instance._currentLobby.MaxMembers = next;
			MPConfig.MaxPlayers = next;
			RefreshRuleRows();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] set max players: {ex}");
		}
	}

	private static ulong CurrentHostId() {
		try {
			return MPSteamworks.Instance._currentLobby.Owner.Id;
		} catch {
			return MPSteamworks.Instance.HostSteamId;
		}
	}

	private static int CurrentMaxPlayers() {
		try {
			return MPSteamworks.Instance._currentLobby.MaxMembers;
		} catch {
			return 8;
		}
	}

	private static Transform? FindTemplate(string name) {
		// the settings menu lives in its own inactive root, so GameObject.Find cannot see it
		foreach (var transform in Resources.FindObjectsOfTypeAll<Transform>()) {
			if (transform == null || transform.name != name) continue;
			if (transform.gameObject.scene.IsValid() && transform.gameObject.hideFlags == HideFlags.None)
				return transform;
		}
		return null;
	}

	#endregion

	#region[Events]

	private void HandleSceneLoaded(Scene scene, LoadSceneMode mode) {
		if (scene.name != "Main-Menu") return;
		if (!MPCore.IsInLobby) {
			ReturningToLobby = false;
			CloseUi();
		}
	}

	private void HandleLobbyDataChanged(Dictionary<string, string> changedData) {
		if (changedData == null) return;

		if (changedData.ContainsKey(MPKeys.LOBBY_PHASE)) {
			string phase = GetPhase();
			if (phase == PHASE_RUN) {
				if (MPSteamworks.IsClient)
					MPSteamworks.Instance.SetMemberData(MPKeys.READY, "0");
				// keep the late-join lobby open; everyone already in the run closes theirs
				if (UiOpen && !_lateJoin) CloseUi();
			} else if (phase == PHASE_LOBBY) {
				_lateJoin = false;
				GhostSync.PendingLateJoin = false;
				if (MPSteamworks.IsClient) {
					// a run ended; the next one needs a fresh READY from everyone
					MPSteamworks.Instance.SetMemberData(MPKeys.READY, "0");
					if (UiOpen) {
						ApplyHostSettingsFromLobby();
					} else if (!ReturningToLobby && !CL_GameManager.runHasEnded
						&& SceneManager.GetActiveScene().name != "Main-Menu") {
						// the host ended the run: follow to the lobby
						ReturningToLobby = true;
						CL_GameManager.gMan?.LoadScene("Main-Menu");
					}
				}
			}
		}

		if (changedData.ContainsKey(MPKeys.GAMEMODE_JSON)) {
			if (UiOpen && !MPSteamworks.IsHost) ApplyHostSettingsFromLobby();
		}

	}

	private void HandleLobbyHostChanged(Friend oldHost, bool wasHost) {
		// a still-waiting late joiner must re-announce itself to the new host
		if (_lateJoin) {
			if (MPSteamworks.IsHost) GhostSync.MarkLocalLateJoinHost();
			else GhostSync.NotifyLateJoinLobby();
		}
		if (!UiOpen) return;
		MPCore.SystemMessage(Localization.Get("LobbySync.HostChanged", new Friend(CurrentHostId()).Name),
			UI_Manager.UIDisplayType.TipHeader);
		// mid-run the published seed must survive; only lobby-phase settings are republished
		if (MPSteamworks.IsHost && InLobbyPhase) PublishHostSettings();
		// rebuild the rows so the new host/client lock state takes effect
		_panel?.ModeSetup();
		RefreshAvatars();
		UpdatePlayButton();
	}

	private void HandleLobbyMemberJoined(Friend friend) {
		if (!UiOpen) return;
		RefreshAvatars();
		UpdatePlayButton();
	}

	private void HandleLobbyMemberLeft(Friend friend) {
		if (!UiOpen) return;
		RefreshAvatars();
		UpdatePlayButton();
	}

	private void HandleMemberDataChanged(Friend steamId, Dictionary<string, string> data) {
		if (!UiOpen || data == null) return;
		RefreshAvatars();
		UpdatePlayButton();
	}

	#endregion

	#region[Main menu]

	/// <summary>Open the game's own Play menu, which contains the gamemode screen.</summary>
	private static void OpenOriginalPlayMenu() {
		try {
			// the custom multi-play screen would stay visible behind the original play menu
			var mpScreen = GameObject.Find("Canvas - Screens/Screens/Canvas - Screen - Play/Multi Play Menu");
			if (mpScreen != null) mpScreen.GetComponent<UI_MenuScreen>()?.CloseScreen();

			var playButton = GameObject.Find("Canvas - Main Menu/Main Menu/Main Menu Buttons/Play Game");
			var menuButton = playButton?.GetComponent<UI_MenuButton>();
			if (menuButton != null) {
				menuButton.OpenScreen();
				return;
			}

			var playMenu = GameObject.Find("Canvas - Screens/Screens/Canvas - Screen - Play/Play Menu");
			playMenu?.GetComponent<UI_MenuScreen>()?.Open();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] open play menu: {ex}");
		}
	}

	#endregion
}
