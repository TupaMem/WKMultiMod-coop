using Steamworks;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.UI;

/// <summary>
/// Text chat during a run. Enter opens the line, Enter sends it to every player, Esc cancels. The player's controls are
/// locked while the line is open, and the lines fade out after a few seconds. Sent as PacketType.Chat.
/// </summary>
public class ChatUI : MonoSingleton<ChatUI> {
	private const int MAX_LINES = 10;
	private const int MAX_LENGTH = 140;
	private const float VISIBLE_SECONDS = 12f;
	private const float FADE_SECONDS = 3f;
	// shortcut: a flat limit against spam, not a server-side rule; raise it if players complain
	private const float SEND_INTERVAL = 0.5f;

	private readonly List<(string text, float time)> _lines = new();
	private readonly StringBuilder _input = new();
	private bool _open;
	private bool _locked;
	private float _lastSend = float.NegativeInfinity;
	private GUIStyle _style;

	public bool IsOpen => _open;

	private void Update() {
		if (!_open) {
			if (CanOpen() && ChatKeyDown()) {
				// the same frame's input still holds this Enter, so the line starts on the next frame
				_open = true;
				_input.Clear();
			}
			return;
		}

		var gm = CL_GameManager.gMan;
		if (gm == null || !MPCore.IsInLobby) {
			Close(send: false);
			return;
		}
		if (!_locked) {
			gm.lockPlayerInput = true;
			_locked = true;
		}
		if (Input.GetKeyDown(KeyCode.Escape)) {
			Close(send: false);
			return;
		}
		foreach (char c in Input.inputString) {
			if (c == '\n' || c == '\r') {
				Close(send: true);
				return;
			}
			if (c == '\b') {
				if (_input.Length > 0) _input.Length--;
			} else if (c >= ' ' && c != '\u007f' && _input.Length < MAX_LENGTH) {
				_input.Append(c);
			}
		}
	}

	/// <summary>The chat key from the options (Enter by default, the numpad Enter with it).</summary>
	private static bool ChatKeyDown() {
		var keyboard = UnityEngine.InputSystem.Keyboard.current;
		if (keyboard == null) return Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
		var key = MPConfig.ChatKey;
		if (key == UnityEngine.InputSystem.Key.Enter && keyboard.numpadEnterKey.wasPressedThisFrame) return true;
		try {
			return keyboard[key].wasPressedThisFrame;
		} catch {
			return false;
		}
	}

	private static bool CanOpen() {
		var gm = CL_GameManager.gMan;
		return MPCore.IsInLobby && gm != null && !gm.isPaused;
	}

	private void Close(bool send) {
		if (send) Send(_input.ToString());
		_open = false;
		_input.Clear();
		var gm = CL_GameManager.gMan;
		// a pause that started in the meantime keeps its own lock
		if (_locked && gm != null && !gm.isPaused) gm.lockPlayerInput = false;
		_locked = false;
	}

	private void Send(string raw) {
		string text = Clean(raw);
		if (text.Length == 0 || Time.unscaledTime - _lastSend < SEND_INTERVAL) return;
		_lastSend = Time.unscaledTime;
		string name = PlayerName();
		Add(name, text);
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.Chat);
		writer.Put(name);
		writer.Put(text);
		MPSteamworks.Instance.Broadcast(writer, Steamworks.Data.SendType.Reliable);
	}

	/// <summary>A line from another player (called by the packet handler).</summary>
	public void Receive(string name, string text) => Add(Clean(name), Clean(text));

	private void Add(string name, string text) {
		if (string.IsNullOrEmpty(text)) return;
		_lines.Add((name + ": " + text, Time.unscaledTime));
		while (_lines.Count > MAX_LINES) _lines.RemoveAt(0);
	}

	// the name others see on this player's tag, as in MPCore
	private static string PlayerName() => MPConfig.RemotePlayerName == "" ? SteamClient.Name : MPConfig.RemotePlayerName;

	// no control characters and no angle brackets (the game's text fields read rich text tags)
	private static string Clean(string raw) {
		if (string.IsNullOrEmpty(raw)) return "";
		var sb = new StringBuilder(raw.Length);
		foreach (char c in raw) {
			if (c >= ' ' && c != '<' && c != '>' && c != '\u007f') sb.Append(c);
		}
		string s = sb.ToString().Trim();
		return s.Length > MAX_LENGTH ? s.Substring(0, MAX_LENGTH) : s;
	}

	private void OnGUI() {
		if (!MPCore.IsInLobby) return;
		_style ??= new GUIStyle(GUI.skin.label) { fontSize = 15, richText = false, wordWrap = false, alignment = TextAnchor.MiddleLeft };
		float now = Time.unscaledTime;
		float y = Screen.height - 150f;
		for (int i = _lines.Count - 1; i >= 0; i--) {
			float age = now - _lines[i].time;
			if (age > VISIBLE_SECONDS + FADE_SECONDS) continue;
			float alpha = age <= VISIBLE_SECONDS ? 1f : 1f - (age - VISIBLE_SECONDS) / FADE_SECONDS;
			GUI.color = new Color(1f, 1f, 1f, alpha);
			GUI.Label(new Rect(12f, y, Screen.width * 0.6f, 20f), _lines[i].text, _style);
			y -= 20f;
		}
		if (_open) {
			GUI.color = Color.white;
			bool caret = ((int)(now * 2f)) % 2 == 0;
			GUI.Label(new Rect(12f, Screen.height - 120f, Screen.width * 0.6f, 24f), "> " + _input + (caret ? "_" : ""), _style);
		}
		GUI.color = Color.white;
	}
}
