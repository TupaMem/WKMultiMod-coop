using Steamworks;
using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.UI;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;

namespace WKMPMod.UI;

/// <summary>
/// The player's own multiplayer options, opened by Options in the MULTI PLAY menu: name, model and colour others see,
/// the size of the name tags above other players, the chat key and the grab mode key. Every change is saved to the
/// mod's config at once and, inside a lobby, published to the other players.
/// </summary>
public class UI_MPOptionsPane : MonoBehaviour {
	private static readonly float[] TAG_SCALES = { 0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f };

	private TMP_FontAsset? _font;
	private TMP_InputField? _nameInput;
	private TMP_Text? _model, _color, _tags, _chatKey, _grabKey, _drone;
	private RawImage? _dronePreview;
	// the row waiting for a key press, or null
	private TMP_Text? _capturing;

	/// <summary>Builds the pane over <paramref name="like"/>'s rect, inactive; <paramref name="onBack"/> closes it.</summary>
	public static UI_MPOptionsPane Create(Transform parent, RectTransform like, TMP_FontAsset? font, Action onBack) {
		var go = new GameObject("MP Options Pane", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
		go.transform.SetParent(parent, false);
		var rect = (RectTransform)go.transform;
		rect.anchorMin = like.anchorMin;
		rect.anchorMax = like.anchorMax;
		rect.pivot = like.pivot;
		rect.anchoredPosition = like.anchoredPosition;
		rect.sizeDelta = like.sizeDelta;
		go.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.55f);
		var layout = go.GetComponent<VerticalLayoutGroup>();
		layout.childAlignment = TextAnchor.MiddleCenter;
		layout.spacing = 10f;
		layout.padding = new RectOffset(40, 40, 30, 30);
		layout.childControlWidth = layout.childControlHeight = false;
		layout.childForceExpandWidth = layout.childForceExpandHeight = false;

		var pane = go.AddComponent<UI_MPOptionsPane>();
		pane._font = font;
		pane.Label(Localization.Get("UI_Options.Title"), 40f, interactive: false);
		pane._nameInput = pane.NameInput();
		pane._model = pane.Label("", 30f, onClick: pane.NextModel);
		pane._color = pane.Label("", 30f, onClick: pane.NextColor);
		pane._tags = pane.Label("", 30f, onClick: pane.NextTagScale);
		pane._dronePreview = pane.Preview();
		pane._drone = pane.Label("", 30f, onClick: pane.NextDrone);
		pane._chatKey = pane.Label("", 30f, onClick: () => pane.BeginCapture(pane._chatKey));
		pane._grabKey = pane.Label("", 30f, onClick: () => pane.BeginCapture(pane._grabKey));
		pane.Label(Localization.Get("UI_Options.Back"), 30f, onClick: onBack);
		pane.Refresh();
		go.SetActive(false);
		return pane;
	}

	private void OnEnable() {
		_capturing = null;
		Refresh();
	}

	private void Update() {
		if (_capturing == null) return;
		var keyboard = Keyboard.current;
		if (keyboard == null) return;
		if (keyboard.escapeKey.wasPressedThisFrame) {
			_capturing = null;
			Refresh();
			return;
		}
		foreach (var key in keyboard.allKeys) {
			if (key == null || !key.wasPressedThisFrame) continue;
			if (_capturing == _chatKey) {
				MPConfig.ChatKey = key.keyCode;
			} else {
				MPConfig.ToggleKey = key.name;
				MPCore.Instance?.RebindToggleKey();
			}
			_capturing = null;
			Refresh();
			return;
		}
	}

	private void Refresh() {
		if (_nameInput != null && !_nameInput.isFocused) _nameInput.SetTextWithoutNotify(MPConfig.RemotePlayerName);
		Set(_model, Localization.Get("UI_Options.Model", MPConfig.RemotePlayerModel.ToUpperInvariant()));
		Set(_color, Localization.Get("UI_Options.Color", ColorName(MPConfig.RemotePlayerColor).ToUpperInvariant()));
		if (_color != null) _color.color = MPConfig.RemotePlayerColor;
		Set(_tags, Localization.Get("UI_Options.NameTags", MPConfig.NameTagScale.ToString("0.##")));
		Set(_drone, Localization.Get("UI_Options.GhostDrone", WKMPMod.World.GhostDroneSync.DisplayName(MPConfig.GhostDrone)));
		if (_dronePreview != null) {
			var prefab = WKMPMod.World.GhostDroneSync.Prefab(MPConfig.GhostDrone);
			var picture = prefab != null ? ModelCopy.Preview(prefab) : null;
			_dronePreview.texture = picture;
			_dronePreview.enabled = picture != null;
		}
		Set(_chatKey, _capturing == _chatKey ? Localization.Get("UI_Options.PressKey")
			: Localization.Get("UI_Options.ChatKey", KeyName(MPConfig.ChatKey)));
		Set(_grabKey, _capturing == _grabKey ? Localization.Get("UI_Options.PressKey")
			: Localization.Get("UI_Options.GrabKey", MPConfig.ToggleKey.ToUpperInvariant()));
	}

	private static void Set(TMP_Text? label, string text) {
		if (label != null && label.text != text) label.text = text;
	}

	private static string KeyName(Key key) {
		try {
			var control = Keyboard.current?[key];
			if (control != null && !string.IsNullOrEmpty(control.displayName)) return control.displayName.ToUpperInvariant();
		} catch {
			// a key this keyboard does not have
		}
		return key.ToString().ToUpperInvariant();
	}

	private static string ColorName(Color32 color) {
		foreach (var kv in MPUtil.PlayerColorPresets) {
			if (kv.Key == "default") continue;
			if (kv.Value.r == color.r && kv.Value.g == color.g && kv.Value.b == color.b) return kv.Key;
		}
		return $"{color.r},{color.g},{color.b}";
	}

	#region[Changes]

	private void BeginCapture(TMP_Text? row) {
		_capturing = row;
		Refresh();
	}

	private void SaveName(string text) {
		string name = (text ?? "").Trim();
		MPConfig.RemotePlayerName = name;
		// empty means the Steam name, as in the playername command's readers
		if (MPCore.IsInLobby) MPSteamworks.Instance.SetMemberData(MPKeys.PLAYER_NAME, name == "" ? SteamClient.Name : name);
		Refresh();
	}

	private void NextModel() {
		var models = RPFactoryManager.ModelIDs.OrderBy(m => m == MPKeys.DEFAULT_PREFAB_ID ? "" : m).ToList();
		if (models.Count == 0) return;
		int i = models.IndexOf(MPConfig.RemotePlayerModel);
		string next = models[(i + 1) % models.Count];
		MPConfig.RemotePlayerModel = next;
		if (MPCore.IsInLobby) MPSteamworks.Instance.SetMemberData(MPKeys.PREFAB_ID, next);
		Refresh();
	}

	private void NextColor() {
		var presets = MPUtil.PlayerColorPresets.Where(kv => kv.Key != "default").ToList();
		string current = ColorName(MPConfig.RemotePlayerColor);
		int i = presets.FindIndex(kv => kv.Key == current);
		var next = presets[(i + 1) % presets.Count].Value;
		MPConfig.RemotePlayerColor = next;
		// Instance would create a LocalPlayer on the menu; only an existing one takes the colour
		var local = FindAnyObjectByType<WKMPMod.Components.LocalPlayer>();
		if (local != null) local.SetPlayerColor(next);
		if (MPCore.IsInLobby) MPSteamworks.Instance.SetMemberData(MPKeys.PLAYER_COLOR, MPUtil.SerializePlayerColor(next));
		Refresh();
	}

	private void NextDrone() {
		var models = WKMPMod.World.GhostDroneSync.AvailableModels();
		if (models.Count == 0) return;
		int i = models.IndexOf(MPConfig.GhostDrone);
		string next = models[(i + 1) % models.Count];
		MPConfig.GhostDrone = next;
		if (MPCore.IsInLobby) MPSteamworks.Instance.SetMemberData(WKMPMod.World.GhostDroneSync.MEMBER_DRONE, next);
		Refresh();
	}

	private void NextTagScale() {
		int i = Array.FindIndex(TAG_SCALES, s => Mathf.Approximately(s, MPConfig.NameTagScale));
		MPConfig.NameTagScale = TAG_SCALES[(i + 1) % TAG_SCALES.Length];
		Refresh();
	}

	#endregion

	#region[Widgets]

	private TMP_Text Label(string text, float size, Action? onClick = null, bool interactive = true) {
		var go = new GameObject("Row", typeof(RectTransform), typeof(TextMeshProUGUI));
		go.transform.SetParent(transform, false);
		((RectTransform)go.transform).sizeDelta = new Vector2(700f, size + 14f);
		var label = go.GetComponent<TextMeshProUGUI>();
		if (_font != null) label.font = _font;
		label.fontSize = size;
		label.alignment = TextAlignmentOptions.Center;
		label.textWrappingMode = TextWrappingModes.NoWrap;
		label.richText = false;
		label.text = text;
		label.raycastTarget = interactive && onClick != null;
		if (onClick != null) {
			var button = go.AddComponent<Button>();
			button.targetGraphic = label;
			button.onClick.AddListener(() => onClick());
		}
		return label;
	}

	/// <summary>The ghost drone's picture, 128x128 shown at 160x160.</summary>
	private RawImage Preview() {
		var go = new GameObject("Drone Preview", typeof(RectTransform), typeof(RawImage));
		go.transform.SetParent(transform, false);
		((RectTransform)go.transform).sizeDelta = new Vector2(160f, 160f);
		var image = go.GetComponent<RawImage>();
		image.raycastTarget = false;
		return image;
	}

	/// <summary>One line text field for the name; empty shows (and means) the Steam name.</summary>
	private TMP_InputField NameInput() {
		var go = new GameObject("Name", typeof(RectTransform), typeof(Image), typeof(TMP_InputField));
		go.transform.SetParent(transform, false);
		((RectTransform)go.transform).sizeDelta = new Vector2(520f, 48f);
		go.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.08f);

		var area = new GameObject("Text Area", typeof(RectTransform), typeof(RectMask2D));
		area.transform.SetParent(go.transform, false);
		var areaRect = (RectTransform)area.transform;
		areaRect.anchorMin = Vector2.zero;
		areaRect.anchorMax = Vector2.one;
		areaRect.offsetMin = new Vector2(12f, 4f);
		areaRect.offsetMax = new Vector2(-12f, -4f);

		TextMeshProUGUI Child(string name, string text, Color color) {
			var child = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
			child.transform.SetParent(area.transform, false);
			var r = (RectTransform)child.transform;
			r.anchorMin = Vector2.zero;
			r.anchorMax = Vector2.one;
			r.offsetMin = r.offsetMax = Vector2.zero;
			var t = child.GetComponent<TextMeshProUGUI>();
			if (_font != null) t.font = _font;
			t.fontSize = 28f;
			t.alignment = TextAlignmentOptions.Center;
			t.textWrappingMode = TextWrappingModes.NoWrap;
			t.richText = false;
			t.text = text;
			t.color = color;
			return t;
		}

		var placeholder = Child("Placeholder", Localization.Get("UI_Options.NamePlaceholder", SteamClient.Name), new Color(1f, 1f, 1f, 0.4f));
		var text = Child("Text", "", Color.white);
		var input = go.GetComponent<TMP_InputField>();
		input.textViewport = areaRect;
		input.textComponent = text;
		input.placeholder = placeholder;
		input.characterLimit = 32;
		input.lineType = TMP_InputField.LineType.SingleLine;
		input.richText = false;
		input.onEndEdit.AddListener(SaveName);
		return input;
	}

	#endregion
}
