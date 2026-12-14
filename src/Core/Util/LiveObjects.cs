using HarmonyLib;
using System.Collections.Generic;

namespace WKMPMod.Util;

/// <summary>
/// Objects of one type registered when they start, so the periodic refreshes walk this set instead of searching the
/// whole scene (FindObjectsOfType with inactive objects cost ~40 ms on the host every second: a hitch per refresh).
/// Destroyed objects are dropped on the next walk.
/// </summary>
internal static class LiveObjects<T> where T : UnityEngine.Object {
	private static readonly HashSet<T> _set = new();
	private static readonly List<T> _alive = new();

	public static void Add(T obj) {
		if (obj != null) _set.Add(obj);
	}

	/// <summary>The live objects; the list is reused, do not keep it.</summary>
	public static List<T> Alive() {
		_alive.Clear();
		_set.RemoveWhere(o => o == null);
		_alive.AddRange(_set);
		return _alive;
	}
}

[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.Start))]
internal static class Patch_LiveObjects_Barnacle {
	private static void Postfix(DEN_Barnacle __instance) => LiveObjects<DEN_Barnacle>.Add(__instance);
}

[HarmonyPatch(typeof(DEN_Turret), nameof(DEN_Turret.Start))]
internal static class Patch_LiveObjects_Turret {
	private static void Postfix(DEN_Turret __instance) => LiveObjects<DEN_Turret>.Add(__instance);
}

[HarmonyPatch(typeof(CL_HoldLever), "Awake")]
internal static class Patch_LiveObjects_Lever {
	private static void Postfix(CL_HoldLever __instance) => LiveObjects<CL_HoldLever>.Add(__instance);
}
