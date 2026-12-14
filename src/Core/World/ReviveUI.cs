using HarmonyLib;
using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using WKMPMod.Core;

namespace WKMPMod.World;

/// <summary>
/// Revive list for co-op ghosts.
/// <para>
/// A rest room computer (campaign) gets a "REVIVAL" desktop folder; endless/chimney stations additionally get a
/// button in the perk page. Opening the folder lists every ghost; clicking one asks for confirmation and charges
/// <see cref="GhostSync.Price"/> roaches. Computers that only show notes do not get the folder.
/// </para>
/// </summary>
public static class ReviveUI {
	private const string FOLDER_PREFIX = "MPGHOSTS:";
	private const string GHOST_PREFIX = "MPGHOST:";
	private const string FOLDER_NAME = "REVIVAL";

	private static OS_Folder? _openFolder;

	/// <summary>Adds the revive folder to a rest room / station desktop.</summary>
	public static void Initialize(OS_Filesystem fs, OS_Manager? os = null) {
		try {
			if (fs?.desktop == null || fs.desktop.subFiles == null) return;
			// the host turned revives off in the lobby: no folder, no station button
			if (!GhostSync.RevivesEnabled) return;

			bool savePage = false;
			bool perkPage = false;
			OS_Filesystem.FileInfo? anchor = null;
			foreach (var file in fs.desktop.subFiles) {
				if (file?.data != null && file.data.StartsWith(FOLDER_PREFIX)) return;
				var asset = file?.windowAsset;
				if (asset == null) continue;
				if (asset.GetComponentInChildren<App_SavePage>(true) != null) {
					savePage = true;
					anchor ??= file;
				}
				if (asset.GetComponentInChildren<App_PerkPage>(true) != null) {
					perkPage = true;
					anchor ??= file;
				}
			}
			if (!savePage && !perkPage) return;

			var icon = fs.GetIcon("folder");
			var info = new OS_Filesystem.FileInfo {
				type = OS_Filesystem.FileInfo.fileType.folder,
				name = FOLDER_NAME,
				data = FOLDER_PREFIX + (savePage ? "save" : "perk"),
				useCustomFiletype = true,
				position = FolderIconPosition(fs, anchor),
				icon = icon.icon,
				openIcon = icon.openIcon,
			};
			info.children = BuildFiles();
			fs.CreateFile(info, fs.desktop);
			if (os != null) AddStationButton(os, fs);
			MPMain.LogInfo($"[GhostSync] revive folder added to {fs.desktop.name}");
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive folder init: {ex}");
		}
	}

	/// <summary>One icon cell below the save/perk app icon, kept inside the desktop panel.</summary>
	private static Vector2 FolderIconPosition(OS_Filesystem fs, OS_Filesystem.FileInfo? anchor) {
		Vector2 pos = anchor != null ? anchor.position : new Vector2(20f, -40f);
		Vector2 step = new Vector2(0f, -110f);
		var sorter = fs.desktop.gridSorter;
		if (sorter != null) {
			float cell = sorter.cellSize.y + sorter.spacing.y;
			if (cell > 30f && cell < 400f) step = new Vector2(0f, -cell);
		}
		pos += step;

		var contents = fs.desktop.contents != null ? fs.desktop.contents.GetComponent<RectTransform>() : null;
		if (contents != null && contents.rect.width > 1f && contents.rect.height > 1f) {
			float halfW = contents.rect.width * 0.5f - 40f;
			float halfH = contents.rect.height * 0.5f - 40f;
			if (halfW > 0f) pos.x = Mathf.Clamp(pos.x, -halfW, halfW);
			if (halfH > 0f) pos.y = Mathf.Clamp(pos.y, -halfH, halfH);
		}
		return pos;
	}

	/// <summary>Rebuilds the folder contents for the current ghost set.</summary>
	public static void RefreshFolder(OS_Folder folder) {
		try {
			if (folder == null) return;
			_openFolder = folder;
			if (folder.subFiles != null) {
				foreach (var file in folder.subFiles) {
					if (file?.fileObject != null) UnityEngine.Object.Destroy(file.fileObject.gameObject);
				}
				folder.subFiles.Clear();
			}
			var files = BuildFiles();
			if (folder.file != null) folder.file.fileInfo.children = files;
			folder.CreateFiles(files);
			LayoutIcons(files);
			folder.UpdateInfoText();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive folder refresh: {ex}");
		}
	}

	/// <summary>Icons in a grid from the top-left corner of the folder window.</summary>
	private static void LayoutIcons(List<OS_Filesystem.FileInfo> files) {
		const float cell = 110f, margin = 20f;
		const int columns = 4;
		for (int i = 0; i < files.Count; i++) {
			var rt = files[i].fileObject != null ? files[i].fileObject.GetComponent<RectTransform>() : null;
			if (rt == null) continue;
			rt.anchorMin = new Vector2(0f, 1f);
			rt.anchorMax = new Vector2(0f, 1f);
			rt.pivot = new Vector2(0f, 1f);
			rt.anchoredPosition = new Vector2(margin + (i % columns) * cell, -margin - (i / columns) * cell);
			files[i].position = rt.anchoredPosition;
		}
	}

	/// <summary>Called when the ghost set changes; refreshes the list if it is on screen.</summary>
	public static void Refresh() {
		try {
			var folder = _openFolder;
			if (folder == null || folder.gameObject == null || !folder.gameObject.activeInHierarchy) return;
			RefreshFolder(folder);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive refresh: {ex}");
		}
	}

	/// <summary>Opens the revive folder of the current computer (perk page button).</summary>
	public static void OpenFolder() {
		try {
			var fs = OS_Manager.activeComputer != null ? OS_Manager.activeComputer.GetFilesystem() : null;
			if (fs?.desktop?.subFiles == null) return;
			foreach (var file in fs.desktop.subFiles) {
				if (file?.data == null || !file.data.StartsWith(FOLDER_PREFIX)) continue;
				file.fileObject?.OpenFile();
				return;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] open revive folder: {ex}");
		}
	}

	/// <summary>
	/// Square revive button with the floppy icon on the station screen (top-left, under Exit), outside the perk
	/// window. It opens the revive folder; shown only while there are ghosts.
	/// </summary>
	public static void AddStationButton(OS_Manager os, OS_Filesystem fs) {
		try {
			var root = os.osRoot != null ? os.osRoot.transform : os.transform;
			if (root.Find("MP_ReviveDisk") != null) return;

			var go = new GameObject("MP_ReviveDisk", typeof(RectTransform), typeof(Image), typeof(Button));
			go.transform.SetParent(root, false);
			var rt = (RectTransform)go.transform;
			rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
			rt.pivot = new Vector2(0f, 1f);
			rt.anchoredPosition = new Vector2(24f, -80f);
			rt.sizeDelta = new Vector2(72f, 72f);
			go.transform.SetAsLastSibling();

			var background = go.GetComponent<Image>();
			background.color = new Color(0f, 0f, 0f, 0.6f);
			var button = go.GetComponent<Button>();
			button.targetGraphic = background;
			button.onClick.AddListener(OpenFolder);

			var iconGo = new GameObject("Icon", typeof(RectTransform), typeof(Image));
			iconGo.transform.SetParent(go.transform, false);
			var iconRt = (RectTransform)iconGo.transform;
			iconRt.anchorMin = Vector2.zero;
			iconRt.anchorMax = Vector2.one;
			iconRt.offsetMin = new Vector2(10f, 16f);
			iconRt.offsetMax = new Vector2(-10f, -6f);
			var icon = iconGo.GetComponent<Image>();
			icon.sprite = fs.GetIcon("disk")?.icon;
			icon.preserveAspect = true;
			icon.raycastTarget = false;

			var priceGo = new GameObject("Price", typeof(RectTransform), typeof(TextMeshProUGUI));
			priceGo.transform.SetParent(go.transform, false);
			var priceRt = (RectTransform)priceGo.transform;
			priceRt.anchorMin = new Vector2(0f, 0f);
			priceRt.anchorMax = new Vector2(1f, 0f);
			priceRt.pivot = new Vector2(0.5f, 0f);
			priceRt.anchoredPosition = new Vector2(0f, 2f);
			priceRt.sizeDelta = new Vector2(0f, 16f);
			var price = priceGo.GetComponent<TextMeshProUGUI>();
			price.fontSize = 13f;
			price.alignment = TextAlignmentOptions.Bottom;
			price.raycastTarget = false;

			go.AddComponent<RevivePerkButton>().Setup(go);
			MPMain.LogInfo("[GhostSync] revive button added to the station screen");
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive button: {ex}");
		}
	}

	private static List<OS_Filesystem.FileInfo> BuildFiles() {
		var files = new List<OS_Filesystem.FileInfo>();
		foreach (var id in GhostSync.GhostIds) {
			files.Add(new OS_Filesystem.FileInfo {
				type = OS_Filesystem.FileInfo.fileType.data,
				name = $"{GhostSync.NameOf(id)} ({GhostSync.PriceFor(id)})",
				data = GHOST_PREFIX + id,
				useCustomFiletype = false,
				position = new Vector2(0f, -30f * files.Count),
			});
		}
		return files;
	}

	/// <summary>Intercepts a click on a ghost entry. Returns true when the file was handled.</summary>
	public static bool HandleClick(OS_File file) {
		var info = file?.fileInfo;
		if (info?.data == null || !info.data.StartsWith(GHOST_PREFIX)) return false;
		if (!ulong.TryParse(info.data.Substring(GHOST_PREFIX.Length), out ulong id)) return false;

		var os = OS_Manager.activeComputer;
		if (os == null) return true;
		if (!GhostSync.ReviveAvailable) {
			Show(os, "Revival is not available in this mode.");
			return true;
		}
		int price = GhostSync.PriceFor(id);
		if (CL_GameManager.GetRoaches() < price) {
			Show(os, $"Not enough roaches. Revival costs {price}.");
			return true;
		}
		var packet = new Message_Manager.Message_Packet {
			type = "default",
			message = $"Revive {GhostSync.NameOf(id)} for {price} roaches?",
			closeText = "Revive",
			aText = "Cancel",
			closeFunction = () => GhostSync.RequestRevive(id),
			screenPos = Vector2.zero,
		};
		os.messageManager.CreateMessage(packet);
		return true;
	}

	private static void Show(OS_Manager os, string message) {
		var packet = new Message_Manager.Message_Packet {
			type = "default",
			message = message,
			closeText = "OK",
			screenPos = Vector2.zero,
		};
		os.messageManager.CreateMessage(packet);
	}
}

/// <summary>Keeps the station revive button in sync with the ghost set (hidden without ghosts).</summary>
public class RevivePerkButton : MonoBehaviour {
	private Button? _button;
	private TMP_Text? _label;
	private CanvasGroup? _group;

	public void Setup(GameObject buttonGo) {
		_button = buttonGo.GetComponent<Button>();
		_label = buttonGo.GetComponentInChildren<TMP_Text>(true);
		// hide through a canvas group: deactivating the object would also stop this Update
		_group = buttonGo.GetComponent<CanvasGroup>() ?? buttonGo.AddComponent<CanvasGroup>();
	}

	private void Update() {
		try {
			bool show = GhostSync.GhostCount > 0 && GhostSync.ReviveAvailable;
			if (_group != null) {
				_group.alpha = show ? 1f : 0f;
				_group.blocksRaycasts = show;
				_group.interactable = show;
			}
			if (!show) return;
			if (_label != null) _label.text = GhostSync.Price.ToString();
			if (_button != null) _button.interactable = CL_GameManager.GetRoaches() >= GhostSync.Price;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive button update: {ex}");
		}
	}

	public void Open() {
		try {
			ReviveUI.OpenFolder();
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive button: {ex}");
		}
	}
}

[HarmonyPatch(typeof(OS_Filesystem), nameof(OS_Filesystem.Initialize))]
public static class Patch_ReviveUI_FilesystemInit {
	private static void Postfix(OS_Filesystem __instance, OS_Manager o) {
		try {
			ReviveUI.Initialize(__instance, o);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] filesystem init: {ex}");
		}
	}
}

[HarmonyPatch(typeof(OS_File), nameof(OS_File.OpenFile))]
public static class Patch_ReviveUI_OpenFile {
	private static bool Prefix(OS_File __instance) {
		try {
			if (ReviveUI.HandleClick(__instance)) return false;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive click: {ex}");
		}
		return true;
	}

	private static void Postfix(OS_File __instance) {
		try {
			if (__instance?.fileInfo?.data == null) return;
			if (!__instance.fileInfo.data.StartsWith("MPGHOSTS:")) return;
			var folder = __instance.fileInfo.targetWindow != null
				? __instance.fileInfo.targetWindow.GetComponent<OS_Folder>()
				: null;
			if (folder != null) ReviveUI.RefreshFolder(folder);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] revive folder open: {ex}");
		}
	}
}

