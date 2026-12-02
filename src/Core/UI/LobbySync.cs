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
	private GameObject? _modeButton;
	private GameObject? _teamButton;
	private readonly Dictionary<ulong, GameObject> _avatars = new();
	private GameObject? _maxPlayersRow;
	private Slider? _maxPlayersSlider;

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
			ReturningToLobby = false;
			_lateJoin = false;
			return;
		}

		if (ReturningToLobby && !UiOpen && !_entering
			&& SceneManager.GetActiveScene().name == "Main-Menu" && InLobbyPhase) {
			StartCoroutine(OpenLobbyFromData());
		}

		if (!UiOpen) return;

		// the panel is destroyed together with the main-menu scene
		if (_panel == null || _panel.gameObject == null) {
			UiOpen = false;
			ActivePanel = null;
			_panel = null;
			return;
		}

		CheckKicked();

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
		UpdatePlayButton();
		UpdateMaxPlayersLabel();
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
		AttachPanel(panel);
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
		BuildMaxPlayersSlider(panel);
		UpdatePlayButton();
	}

	#endregion

	#region[PLAY / BACK]

	/// <summary>PLAY was pressed in the lobby panel.</summary>
	public void HandlePlay() {
		if (!UiOpen) return;
		// a client promoted to host while still in the late-join lobby still has to enter the run
		if (_lateJoin) JoinRunAsGhost();
		else if (MPSteamworks.IsHost) HostStartRun();
		else ToggleClientReady();
	}

	/// <summary>BACK was pressed in the lobby panel.</summary>
	public void HandleBack() {
		if (!UiOpen) return;
		LeaveLobby();
	}

	private void ToggleClientReady() {
		if (MPSteamworks.IsHost) return;
		bool ready = MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MPKeys.READY) == "1";
		MPSteamworks.Instance.SetMemberData(MPKeys.READY, ready ? "0" : "1");
		UpdatePlayButton();
		RefreshAvatars();
	}

	private bool AllClientsReady() {
		foreach (var member in MPSteamworks.Instance.Members) {
			if (member.Id == 0 || member.Id == MPSteamworks.UserSteamId) continue;
			if (MPSteamworks.Instance.GetMemberData(member.Id.Value, MPKeys.READY) != "1") return false;
		}
		return true;
	}

	private void HostStartRun() {
		if (!MPSteamworks.IsHost || !InLobbyPhase || !AllClientsReady()) return;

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
		try {
			screen?.CloseWindow();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] close window: {ex}");
		}
	}

	private void CloseUi() {
		UiOpen = false;
		ActivePanel = null;
		_panel = null;
		_avatars.Clear();
		if (_avatarRoot != null) Destroy(_avatarRoot);
		_avatarRoot = null;
		if (_modeButton != null) Destroy(_modeButton);
		_modeButton = null;
		if (_teamButton != null) Destroy(_teamButton);
		_teamButton = null;
		if (_maxPlayersRow != null) Destroy(_maxPlayersRow);
		_maxPlayersRow = null;
		_maxPlayersSlider = null;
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
		UpdatePlayButton();
	}

	#endregion

	#region[UI state]

	private void UpdatePlayButton() {
		if (_panel == null || _panel.playText == null) return;

		var play = FindPlayButton(_panel);
		if (_lateJoin) {
			_panel.playText.text = Localization.Get("LobbySync.JoinRun");
			if (play != null) play.interactable = true;
		} else if (MPSteamworks.IsHost) {
			bool ready = AllClientsReady();
			_panel.playText.text = ready
				? Localization.Get("LobbySync.Play")
				: Localization.Get("LobbySync.Waiting");
			if (play != null) play.interactable = ready;
		} else {
			bool ready = MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MPKeys.READY) == "1";
			_panel.playText.text = ready
				? Localization.Get("LobbySync.CancelReady")
				: Localization.Get("LobbySync.Ready");
			if (play != null) play.interactable = true;
		}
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

	private void BuildAvatarRow(UI_GamemodeScreen_Panel panel) {
		var tab = panel.transform.Find("Pages/Gamemode_NewGame_Screen/Tab Selection Hor");
		if (tab == null) return;

		if (_avatarRoot == null || _avatarRoot.transform.parent != tab) {
			if (_avatarRoot != null) Destroy(_avatarRoot);
			_avatars.Clear();

			_avatarRoot = new GameObject("MP Lobby Avatars",
				typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
			_avatarRoot.transform.SetParent(tab, false);

			var layout = _avatarRoot.GetComponent<HorizontalLayoutGroup>();
			layout.spacing = AVATAR_GAP;
			layout.childAlignment = TextAnchor.MiddleLeft;
			layout.childControlWidth = false;
			layout.childControlHeight = false;
			layout.childForceExpandWidth = false;
			layout.childForceExpandHeight = false;

			var element = _avatarRoot.GetComponent<LayoutElement>();
			element.preferredWidth = 8 * (AVATAR_SIZE + AVATAR_GAP);
			element.preferredHeight = AVATAR_SIZE + 8;
			element.flexibleWidth = 0;
			_avatarRoot.transform.SetAsLastSibling();
		}

		if (_modeButton == null || _modeButton.transform.parent != tab) {
			if (_modeButton != null) Destroy(_modeButton);
			_modeButton = CreateTextButton(tab, "MP Coop Mode", OnModeClicked);
		}
		if (_teamButton == null || _teamButton.transform.parent != tab) {
			if (_teamButton != null) Destroy(_teamButton);
			_teamButton = CreateTextButton(tab, "MP Coop Team", OnTeamClicked);
		}

		RefreshAvatars();
		RefreshTeamButtons();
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
				// keep Unity UI and TextMeshPro; drop the game's menu scripts that would run BACK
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
		WKMPMod.World.CoopTeams.SetMode(!WKMPMod.World.CoopTeams.TeamMode);
		RefreshTeamButtons();
	}

	private void OnTeamClicked() {
		if (!WKMPMod.World.CoopTeams.TeamMode || !InLobbyPhase) return;
		WKMPMod.World.CoopTeams.CycleOwnTeam();
		RefreshTeamButtons();
	}

	private void RefreshTeamButtons() {
		bool teams = WKMPMod.World.CoopTeams.TeamMode;
		if (_modeButton != null) {
			SetButtonText(_modeButton, Localization.Get(teams ? "LobbySync.ModeTeams" : "LobbySync.ModeSolo"));
			var b = _modeButton.GetComponent<Button>();
			if (b != null) b.interactable = MPSteamworks.IsHost;
		}
		if (_teamButton != null) {
			_teamButton.SetActive(teams);
			string team = WKMPMod.World.CoopTeams.TeamOf(MPSteamworks.UserSteamId);
			SetButtonText(_teamButton, team == ""
				? Localization.Get("LobbySync.NoTeam")
				: Localization.Get("LobbySync.Team", team));
		}
	}

	private static void SetButtonText(GameObject go, string text) {
		var label = go.GetComponentInChildren<TMP_Text>(true);
		if (label != null) label.text = text;
	}

	private void RefreshAvatars() {
		if (_avatarRoot == null) return;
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
		foreach (var member in members) {
			ulong id = member.Id.Value;
			if (!_avatars.TryGetValue(id, out var avatar) || avatar == null) {
				avatar = CreateAvatar(member, font);
				_avatars[id] = avatar;
			}

			bool ready = id == hostId
				|| steamworks.GetMemberData(id, MPKeys.READY) == "1";
			var check = avatar.transform.Find("Ready")?.gameObject;
			if (check != null) check.SetActive(ready);
			var teamLabel = avatar.transform.Find("Team")?.GetComponent<TMP_Text>();
			if (teamLabel != null) teamLabel.text = WKMPMod.World.CoopTeams.Label(id);

			var background = avatar.GetComponent<Image>();
			if (background != null) {
				background.color = id == hostId
					? new Color(0.55f, 0.42f, 0.10f, 0.95f)
					: ready
						? new Color(0.15f, 0.45f, 0.20f, 0.95f)
						: new Color(0.12f, 0.12f, 0.12f, 0.95f);
			}
		}

		if (_avatarRoot.transform is RectTransform rect)
			LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
	}

	private GameObject CreateAvatar(Friend friend, TMP_FontAsset? font) {
		var go = new GameObject($"Avatar_{friend.Id.Value}",
			typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
		go.transform.SetParent(_avatarRoot!.transform, false);

		var rect = (RectTransform)go.transform;
		rect.sizeDelta = new Vector2(AVATAR_SIZE, AVATAR_SIZE);

		var element = go.GetComponent<LayoutElement>();
		element.preferredWidth = AVATAR_SIZE;
		element.preferredHeight = AVATAR_SIZE;
		element.flexibleWidth = 0;
		element.flexibleHeight = 0;

		var background = go.GetComponent<Image>();
		background.color = new Color(0.12f, 0.12f, 0.12f, 0.95f);

		var button = go.GetComponent<Button>();
		button.targetGraphic = background;
		button.onClick.AddListener(() => OnAvatarClicked(friend.Id.Value));

		var pictureGo = new GameObject("Picture", typeof(RectTransform), typeof(Image));
		pictureGo.transform.SetParent(go.transform, false);
		var pictureRect = (RectTransform)pictureGo.transform;
		pictureRect.anchorMin = Vector2.zero;
		pictureRect.anchorMax = Vector2.one;
		pictureRect.offsetMin = new Vector2(2f, 2f);
		pictureRect.offsetMax = new Vector2(-2f, -2f);
		var picture = pictureGo.GetComponent<Image>();
		picture.preserveAspect = true;
		picture.enabled = false;
		StartCoroutine(LoadAvatar(friend, picture));

		var checkGo = new GameObject("Ready", typeof(RectTransform), typeof(TextMeshProUGUI));
		checkGo.transform.SetParent(go.transform, false);
		var checkRect = (RectTransform)checkGo.transform;
		checkRect.anchorMin = new Vector2(1f, 0f);
		checkRect.anchorMax = new Vector2(1f, 0f);
		checkRect.pivot = new Vector2(1f, 0f);
		checkRect.anchoredPosition = new Vector2(-2f, 2f);
		checkRect.sizeDelta = new Vector2(20f, 20f);
		var check = checkGo.GetComponent<TextMeshProUGUI>();
		if (font != null) check.font = font;
		check.text = "✓";
		check.fontSize = 18f;
		check.color = new Color(0.35f, 0.95f, 0.45f, 1f);
		check.alignment = TextAlignmentOptions.BottomRight;
		check.raycastTarget = false;
		checkGo.SetActive(false);

		var teamGo = new GameObject("Team", typeof(RectTransform), typeof(TextMeshProUGUI));
		teamGo.transform.SetParent(go.transform, false);
		var teamRect = (RectTransform)teamGo.transform;
		teamRect.anchorMin = new Vector2(0f, 1f);
		teamRect.anchorMax = new Vector2(0f, 1f);
		teamRect.pivot = new Vector2(0f, 1f);
		teamRect.anchoredPosition = new Vector2(2f, -2f);
		teamRect.sizeDelta = new Vector2(20f, 20f);
		var teamText = teamGo.GetComponent<TextMeshProUGUI>();
		if (font != null) teamText.font = font;
		teamText.fontSize = 18f;
		teamText.color = new Color(1f, 0.85f, 0.3f, 1f);
		teamText.alignment = TextAlignmentOptions.TopLeft;
		teamText.raycastTarget = false;

		return go;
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
		} catch (Exception ex) {
			MPMain.LogWarning($"[LobbySync] avatar load: {ex.Message}");
		}
	}

	private void OnAvatarClicked(ulong playerId) {
		if (!MPSteamworks.IsHost || playerId == MPSteamworks.UserSteamId) return;
		var manager = CL_OverlayUIManager.instance?.messageManager;
		if (manager == null) return;

		var friend = new Friend(playerId);
		manager.CreateMessage(new Message_Manager.Message_Packet {
			type = "default",
			message = Localization.Get("LobbySync.ManageBody", friend.Name),
			closeText = Localization.Get("LobbySync.Nevermind"),
			aText = Localization.Get("LobbySync.Manage"),
			screenPos = Vector2.zero,
			optionAFunction = () => ShowManageActions(friend)
		});
	}

	private void ShowManageActions(Friend friend) {
		var manager = CL_OverlayUIManager.instance?.messageManager;
		if (manager == null) return;
		manager.CreateMessage(new Message_Manager.Message_Packet {
			type = "default",
			message = Localization.Get("LobbySync.ManageActions", friend.Name),
			closeText = Localization.Get("LobbySync.TransferHost"),
			aText = Localization.Get("LobbySync.Kick"),
			screenPos = Vector2.zero,
			closeFunction = () => HostTransfer(friend.Id.Value),
			optionAFunction = () => HostKick(friend.Id.Value)
		});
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

	public void BuildMaxPlayersSlider(UI_GamemodeScreen_Panel panel) {
		if (!UiOpen || panel == null || panel.settingRoot == null) return;

		if (_maxPlayersRow != null) {
			Destroy(_maxPlayersRow);
			_maxPlayersRow = null;
			_maxPlayersSlider = null;
		}

		try {
			var template = FindTemplate("Slider - Mouse Sensitivity X");
			if (template == null) {
				MPMain.LogWarning("[LobbySync] max players slider template not found");
				return;
			}

			_maxPlayersRow = Instantiate(template.gameObject, panel.settingRoot, false);
			_maxPlayersRow.name = "MP Max Players";
			_maxPlayersRow.SetActive(true);

			foreach (var behaviour in _maxPlayersRow.GetComponentsInChildren<MonoBehaviour>(true)) {
				if (behaviour == null) continue;
				string typeName = behaviour.GetType().Name;
				if (typeName == "SliderSettingBinder"
					|| typeName == "TextSettingsBinder"
					|| typeName == "SubmitSlider"
					|| typeName == "DisableOnConsole") {
					DestroyImmediate(behaviour);
				}
			}

			var valueText = _maxPlayersRow.transform.Find("Value (1)");
			if (valueText != null) Destroy(valueText.gameObject);

			var sliderTransform = _maxPlayersRow.transform.Find("Slider");
			if (sliderTransform == null) return;

			var slider = sliderTransform.gameObject.AddComponent<Slider>();
			var fill = sliderTransform.Find("Fill Area/Fill") as RectTransform;
			var handle = sliderTransform.Find("Handle Slide Area/Handle") as RectTransform;
			slider.fillRect = fill;
			slider.handleRect = handle;
			slider.targetGraphic = handle?.GetComponent<Image>();
			slider.direction = Slider.Direction.LeftToRight;
			slider.minValue = 2f;
			slider.maxValue = 8f;
			slider.wholeNumbers = true;
			slider.interactable = MPSteamworks.IsHost;

			int max = CurrentMaxPlayers();
			slider.SetValueWithoutNotify(max);
			slider.onValueChanged.AddListener(OnMaxPlayersChanged);
			_maxPlayersSlider = slider;

			UpdateMaxPlayersLabel();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] max players slider: {ex}");
		}
	}

	private void OnMaxPlayersChanged(float value) {
		if (!MPSteamworks.IsHost) return;
		try {
			int members = Mathf.Max(2, MPSteamworks.Instance.Members.Count);
			int max = Mathf.Clamp(Mathf.RoundToInt(value), members, 8);
			MPSteamworks.Instance._currentLobby.MaxMembers = max;
			_maxPlayersSlider?.SetValueWithoutNotify(max);
			UpdateMaxPlayersLabel();
		} catch (Exception ex) {
			MPMain.LogError($"[LobbySync] set max players: {ex}");
		}
	}

	private void UpdateMaxPlayersLabel() {
		if (_maxPlayersRow == null) return;
		int max = CurrentMaxPlayers();
		var label = _maxPlayersRow.GetComponent<TMP_Text>();
		if (label != null) {
			label.text = Localization.Get("LobbySync.MaxPlayers", max);
		}
		if (!MPSteamworks.IsHost && _maxPlayersSlider != null) {
			_maxPlayersSlider.SetValueWithoutNotify(max);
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

		if (changedData.ContainsKey(MPKeys.KICKED) && UiOpen) CheckKicked();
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
		if (_panel != null) BuildMaxPlayersSlider(_panel);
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
		if (!UiOpen || data == null || !data.ContainsKey(MPKeys.READY)) return;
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
