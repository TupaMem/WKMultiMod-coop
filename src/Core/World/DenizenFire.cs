using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace WKMPMod.World;

// An enemy that another machine owns (its AI is switched off here: NetworkedGameEntity.SetNetworkControl) must not attack,
// shoot, spawn drones or shock from here. The owner does it and applies the damage; a remote model it hits is routed to
// its player (RemotePlayer.Damage). Without this, every machine shot and hit the same player again.
// Only the owner's AI actions remain: the gun and drone visuals of a remote turret follow its synced position.

[HarmonyPatch]
public static class Patch_DenizenFire_Attacks {
	private static IEnumerable<MethodBase> TargetMethods() {
		var types = typeof(Denizen).Assembly.GetTypes()
			.Where(t => t == typeof(Denizen) || t.IsSubclassOf(typeof(Denizen)));
		foreach (var type in types) {
			var attack = type.GetMethod("AttackCheck", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
			if (attack != null) yield return attack;
		}
		foreach (var name in new[] { "Shoot", "ShockPlayer", "DroneCheck" }) {
			foreach (var type in typeof(Denizen).Assembly.GetTypes().Where(t => t.Name == "DEN_Turret" || t.Name == "DEN_GantryTurret")) {
				var m = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
				if (m != null) yield return m;
			}
		}
	}

	private static bool Prefix(object __instance) => !(__instance is AIGameEntity ai && ai.disableAI);
}
