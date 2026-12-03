using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using WKMPMod.Core;

namespace WKMPMod.World;

// While a remote press is replayed (ButtonSync.Applying), a button's events still run on this machine, so timers, sounds
// and other effects happen here too. The doors, toggles and counters among them skip their own state change: the
// acting machine sends that state (DeviceSync), and applying it here would count it twice.

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Open))]
public static class Patch_DeviceReplay_DoorOpen {
	private static bool Prefix() => !ButtonSync.Applying;
}

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Close))]
public static class Patch_DeviceReplay_DoorClose {
	private static bool Prefix() => !ButtonSync.Applying && !SiloDoorSync.SuppressDoorClose;
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.Toggle))]
public static class Patch_DeviceReplay_UTToggle {
	private static bool Prefix() => !ButtonSync.Applying;
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.SetState))]
public static class Patch_DeviceReplay_UTToggleSet {
	private static bool Prefix() => !ButtonSync.Applying;
}

// a toggle button replays with its events but without the state change: the new state is the opposite of the
// current one (the sender's state arrives as well and sets it exactly)
[HarmonyPatch(typeof(CL_ToggleButton), "Toggle")]
public static class Patch_DeviceReplay_ToggleButtonFlip {
	private static bool Prefix(CL_ToggleButton __instance) {
		if (!ButtonSync.Applying) return true;
		bool next = !__instance.state;
		__instance.SetStateWithoutEvent(next);
		(next ? __instance.onEvent : __instance.offEvent)?.Invoke();
		return false;
	}
}

[HarmonyPatch(typeof(CL_ToggleButton), nameof(CL_ToggleButton.SetState))]
public static class Patch_DeviceReplay_ToggleButtonSet {
	private static bool Prefix() => !ButtonSync.Applying;
}

// counters, including subclasses that override AddCount or Reset
[HarmonyPatch]
public static class Patch_DeviceReplay_Counter {
	private static IEnumerable<MethodBase> TargetMethods() {
		var types = typeof(UT_Counter).Assembly.GetTypes().Where(t => t == typeof(UT_Counter) || t.IsSubclassOf(typeof(UT_Counter)));
		foreach (var type in types) {
			foreach (var name in new[] { "AddCount", "Reset" }) {
				var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
				if (method != null) yield return method;
			}
		}
	}

	private static bool Prefix() => !ButtonSync.Applying;

	private static void Postfix(UT_Counter __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendCounter(__instance);
	}
}
