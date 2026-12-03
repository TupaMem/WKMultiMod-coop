using HarmonyLib;
using Steamworks;
using WKMPMod.Core;
using WKMPMod.NetWork;
using WKMPMod.UI;

namespace WKMPMod.Patch;

/// <summary>PLAY in the lobby starts the run (host) or toggles ready (client).</summary>
[HarmonyPatch(typeof(UI_GamemodeScreen_Panel), nameof(UI_GamemodeScreen_Panel.LoadGamemode))]
public class Patch_UI_GamemodeScreen_Panel_LoadGamemode {
	static bool Prefix(UI_GamemodeScreen_Panel __instance) {
		if (!LobbySync.UiOpen || LobbySync.ActivePanel != __instance) return true;
		LobbySync.Instance.HandlePlay();
		return false;
	}
}

/// <summary>BACK in the lobby leaves the Steam lobby instead of returning to the info page.</summary>
[HarmonyPatch(typeof(UI_GamemodeScreen_Panel), nameof(UI_GamemodeScreen_Panel.CloseSettingsPanel))]
public class Patch_UI_GamemodeScreen_Panel_CloseSettingsPanel {
	static bool Prefix(UI_GamemodeScreen_Panel __instance) {
		if (!LobbySync.UiOpen || LobbySync.ActivePanel != __instance) return true;
		LobbySync.Instance.HandleBack();
		return false;
	}
}

/// <summary>FillSettings destroys the setting rows; re-add the max-players slider after every rebuild.</summary>
[HarmonyPatch(typeof(UI_GamemodeScreen_Panel), nameof(UI_GamemodeScreen_Panel.FillSettings))]
public class Patch_UI_GamemodeScreen_Panel_FillSettings {
	static void Postfix(UI_GamemodeScreen_Panel __instance) {
		if (!LobbySync.UiOpen || LobbySync.ActivePanel != __instance) return;
		LobbySync.Instance.BuildMaxPlayersSlider(__instance);
		LobbySync.Instance.BuildRuleRows(__instance);
	}
}

/// <summary>Clients cannot change the host's gamemode settings; host changes are published.</summary>
[HarmonyPatch(typeof(UI_GamemodeSetting), nameof(UI_GamemodeSetting.ToggleSetting))]
public class Patch_UI_GamemodeSetting_ToggleSetting {
	static bool Prefix() => !LobbySync.IsClientSettingsLocked;

	static void Postfix() {
		if (LobbySync.UiOpen && MPSteamworks.IsHost)
			LobbySync.Instance.PublishHostSettings();
	}
}

/// <summary>Keep the client's toggles visually locked after the vanilla colour refresh re-enables them.</summary>
[HarmonyPatch(typeof(UI_GamemodeSetting), "UpdateColor")]
public class Patch_UI_GamemodeSetting_UpdateColor {
	static void Postfix(UI_GamemodeSetting __instance) {
		if (!LobbySync.IsClientSettingsLocked) return;
		if (__instance.toggle != null) __instance.toggle.interactable = false;
	}
}

/// <summary>The score screen returns to the main menu; keep the Steam lobby and go back to the lobby phase.</summary>
[HarmonyPatch(typeof(UT_GameStateController), nameof(UT_GameStateController.LoadMainMenu))]
public class Patch_UT_GameStateController_LoadMainMenu {
	static void Prefix() {
		if (!MPCore.IsInLobby) return;
		LobbySync.ReturningToLobby = true;
		// a player that finished (or quit) must not end the run for players still in it:
		// the host hands the lobby to a member that is still playing, and the lobby phase stays "run"
		if (MPSteamworks.IsHost && !WKMPMod.World.GhostSync.RunOver && LobbySync.Instance != null
			&& LobbySync.Instance.HandOffHostIfOthersPlay()) return;
		LobbySync.Instance?.PrepareReturnToLobby();
	}
}
