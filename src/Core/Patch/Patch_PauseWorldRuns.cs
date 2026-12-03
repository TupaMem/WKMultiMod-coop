using HarmonyLib;
using UnityEngine;
using WKMPMod.Core;

namespace WKMPMod.Patch;

/// <summary>
/// In a multiplayer run the Esc menu does not freeze the world: time keeps running for the shared mass and the other
/// players. Only the local player input is locked while the menu is open (the flag the command console uses).
/// Scripted pauses (cutscenes, loading, the death screen) still go through the vanilla path.
/// </summary>
[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.Pause))]
public static class Patch_PauseWorldRuns {
	private static bool Prefix(CL_GameManager __instance) {
		if (!MPCore.IsInLobby || CL_GameManager.runHasEnded || __instance.isPaused) return true;
		if (!InputManager.GetButton("Pause").Down) return true; // not the Esc key
		Cursor.lockState = CursorLockMode.None;
		CL_GameManager.showCursor = true;
		__instance.pauseMenu.SetActive(true);
		AudioListener.pause = true;
		__instance.lockPlayerInput = true;
		return false;
	}
}

[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.UnPause))]
public static class Patch_PauseWorldRuns_UnPause {
	private static void Postfix(CL_GameManager __instance) => __instance.lockPlayerInput = false;
}
