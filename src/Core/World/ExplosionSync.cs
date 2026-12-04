using HarmonyLib;
using Steamworks.Data;
using System;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Explosions (UT_Explosion.Explode). The machine that explodes sends the blast point and the explosion's name, and the
/// others replay its world part: the camera shakes, and the props in range (barrels, crates) take the same damage, so
/// they break there too. Players and enemies are not replayed: a remote player takes the blast through PvP, and an enemy
/// through its owner, as before, so nothing is counted twice. Fire and hit freeze stay with the machine that exploded.
/// </summary>
public static class ExplosionSync {
	public const byte KIND_EXPLOSION = 38; // Vector3 point, ulong path key, string explosion name

	/// <summary>True while a scene explosion starts with its level (its Start calls Explode): such a blast is not sent.</summary>
	internal static bool InStart;

	internal static void Send(UT_Explosion explosion) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_EXPLOSION);
		writer.Put(explosion.transform.position);
		writer.Put(PropSync.KeyOf(explosion));
		writer.Put(explosion.gameObject.name.Replace("(Clone)", ""));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[ExplosionSync] {explosion.gameObject.name} at {explosion.transform.position}");
	}

	public static void Handle(DataReader reader) {
		Vector3 point = reader.GetVector3();
		ulong key = reader.GetULong();
		string name = reader.GetString();
		UT_Explosion? source = Find(key, name);
		if (source == null) {
			MPMain.LogWarning($"[ExplosionSync] no explosion named {name}");
			return;
		}
		ButtonSync.Replay(() => Replay(source!, point));
	}

	// the explosion at the same path (a scene object), else one of the same name: a spawned blast has its prefab's settings
	private static UT_Explosion? Find(ulong key, string name) {
		UT_Explosion? byName = null;
		foreach (UT_Explosion explosion in Resources.FindObjectsOfTypeAll<UT_Explosion>()) {
			if (explosion.gameObject.name.Replace("(Clone)", "") != name) continue;
			if (PropSync.KeyOf(explosion) == key) return explosion;
			byName ??= explosion;
		}
		return byName;
	}

	// the world part of Explode: a prop (CL_Prop) takes the same damage and push; a player or an enemy does not
	private static void Replay(UT_Explosion explosion, Vector3 point) {
		CL_CameraControl.ShakeAtPosition(point, explosion.shakeMagnitude, explosion.shakeDistance);
		foreach (Collider hit in Physics.OverlapSphere(point, explosion.maxDistance, explosion.hitMask)) {
			ObjectTagger tagger = hit.GetComponent<ObjectTagger>();
			if (tagger == null) continue;
			Hitbox hitbox = hit.GetComponent<Hitbox>();
			GameEntity entity = hitbox == null ? hit.GetComponent<GameEntity>() : hitbox.GetGameEntity();
			if (entity != null && !IsProp(entity)) continue;
			float distance = Vector3.Distance(point, hit.transform.position);
			foreach (UT_Explosion.ExplosionEffect effect in explosion.effects) {
				if (!tagger.HasTagInList(effect.hitTags.ToArray())) continue;
				if (distance > effect.distance) break;
				float t = distance / effect.distance;
				var info = Damageable.DamageInfo.CreateDamageInfo(effect.damage * effect.damageCurve.Evaluate(t) * explosion.damageMult, explosion.damageType, explosion.damageTags);
				info.position = point;
				if (entity == null) {
					hit.GetComponent<Damageable>()?.Damage(info);
					continue;
				}
				float push = effect.force * effect.forceCurve.Evaluate(t);
				entity.Damage(info);
				entity.AddForce((entity.transform.position - point).normalized * push + Vector3.up * effect.upwardsForce * effect.forceCurve.Evaluate(t));
				Rigidbody body = hit.GetComponent<Rigidbody>();
				if (body != null) body.AddTorque(UnityEngine.Random.insideUnitSphere * effect.torqueMultiplier * push);
				break;
			}
		}
	}

	// a remote player is a CL_Prop too (its puppet), but its damage comes through its owner
	private static bool IsProp(GameEntity entity) => entity is CL_Prop && entity is not WKMPMod.Components.RemotePlayer;
}

[HarmonyPatch(typeof(UT_Explosion), "Start")]
public static class Patch_ExplosionSync_Start {
	private static void Prefix() => ExplosionSync.InStart = true;
	private static void Postfix() => ExplosionSync.InStart = false;
}

[HarmonyPatch(typeof(UT_Explosion), nameof(UT_Explosion.Explode))]
public static class Patch_ExplosionSync_Explode {
	private static void Postfix(UT_Explosion __instance) {
		try {
			// a replayed blast is not sent back; a scene explosion that starts with its level is the scene's own, on every machine
			if (ButtonSync.Applying || (ExplosionSync.InStart && !__instance.gameObject.name.EndsWith("(Clone)"))) return;
			ExplosionSync.Send(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[ExplosionSync] {ex}");
		}
	}
}
