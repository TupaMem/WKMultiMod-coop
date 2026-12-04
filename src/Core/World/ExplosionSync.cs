using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Team;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Explosions (UT_Explosion.Explode), sent through CallSync with the blast point, its rotation and the explosion's name.
/// The others replay the world part: the camera shakes, and the props in range (barrels, crates) take the same damage, so
/// they break there too. Only props are replayed: a player and an enemy take the blast through PvP and their owner, a board
/// breaks through BreakSync, and another UT_Damage keeps its own sync, so nothing runs twice. A spawned blast (a grenade's)
/// also shows its effect on each machine: a copy of its effect object with the blast itself off, so the sound and particles
/// play here and nothing is damaged. A blast that a replay starts here is not run again: its own packet brings it.
/// Fire and hit freeze stay with the machine that exploded.
/// </summary>
public static class ExplosionSync {
	/// <summary>True while a scene explosion starts with its level (its Start calls Explode): such a blast is not sent.</summary>
	internal static bool InStart;

	internal static void Send(UT_Explosion explosion) {
		if (!MPCore.CanSync) return;
		CallSync.Send(CallSync.ROW_EXPLOSION, explosion, w => {
			w.Put(explosion.transform.position);
			w.Put(explosion.transform.rotation);
			w.Put(explosion.gameObject.name); // "(Clone)" marks a spawned blast
		});
		MPMain.LogInfo($"[ExplosionSync] {explosion.gameObject.name} at {explosion.transform.position}");
	}

	// the payload that CallSync reads after the key: the blast point, its rotation and the explosion's name
	internal static void Handle(ulong key, DataReader reader) {
		Vector3 point = reader.GetVector3();
		Quaternion rotation = reader.GetQuaternion();
		string name = reader.GetString();
		string baseName = name.Replace("(Clone)", "");
		UT_Explosion? source = Find(key, baseName);
		if (source == null) {
			MPMain.LogWarning($"[ExplosionSync] no explosion named {baseName}");
			return;
		}
		ButtonSync.Replay(() => Replay(source!, point));
		if (name.EndsWith("(Clone)")) ShowEffect(baseName, point, rotation);
		else PlayRecycleEffects(source!);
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

	// the blast's own object: a prefab asset if one is loaded, else the level's copy; never a spawned copy
	private static GameObject? TemplateOf(string name) {
		GameObject? inLevel = null;
		foreach (UT_Explosion explosion in Resources.FindObjectsOfTypeAll<UT_Explosion>()) {
			if (explosion.gameObject.name != name) continue;
			if (!explosion.gameObject.scene.IsValid()) return explosion.gameObject;
			inLevel ??= explosion.gameObject;
		}
		return inLevel;
	}

	// the effect of a spawned blast: a copy of its object with the blast off (its Start would explode here), so its sound and
	// particles play. Only effects are copied: they remove themselves and hold no gameplay part (a hitbox, an item, a damage object)
	private static void ShowEffect(string name, Vector3 point, Quaternion rotation) {
		GameObject? template = TemplateOf(name);
		if (template == null || !IsEffect(template)) return;
		GameObject copy = UnityEngine.Object.Instantiate(template, point, rotation);
		foreach (UT_Explosion blast in copy.GetComponentsInChildren<UT_Explosion>(true)) blast.enabled = false;
		copy.SetActive(true);
	}

	// the particles of a scene blast that a recycler's event fires (the rebar's): that event plays them on the machine that
	// recycled, so they play here too. Its other calls are game state (score, events, timers), so only particles are replayed
	private static void PlayRecycleEffects(UT_Explosion explosion) {
		ENV_Recycler? recycler = explosion.GetComponentInParent<ENV_Recycler>(true);
		if (recycler == null) return;
		foreach (ENV_Recycler.RecycleEvent entry in recycler.recycleEvents) {
			var unityEvent = entry.recycleUnityEvent;
			int count = unityEvent.GetPersistentEventCount();
			bool fires = false;
			for (int i = 0; i < count; i++) fires |= unityEvent.GetPersistentTarget(i) == explosion;
			if (!fires) continue;
			for (int i = 0; i < count; i++) if (unityEvent.GetPersistentTarget(i) is ParticleSystem particles) particles.Play();
			return;
		}
	}

	private static bool IsEffect(GameObject template) =>
		template.GetComponentInChildren<UT_DestroyAfterTime>(true) != null
		&& template.GetComponentInChildren<ObjectTagger>(true) == null
		&& template.GetComponentInChildren<Hitbox>(true) == null
		&& template.GetComponentInChildren<GameEntity>(true) == null
		&& template.GetComponentInChildren<Damageable>(true) == null;

	// the world part of Explode: a prop (CL_Prop) takes the same damage and push. This machine's own player takes the push only
	// (its damage comes from the sender's packet), and only when PvP is on for it. A remote player is pushed by its own machine
	private static void Replay(UT_Explosion explosion, Vector3 point) {
		CL_CameraControl.ShakeAtPosition(point, explosion.shakeMagnitude, explosion.shakeDistance);
		bool pvp = TeamRuleManager.GetActiveRuleRef(MPCore.CurrentTeam).pvp;
		var pushed = new HashSet<GameEntity>(); // each entity once, as the game's Explode
		foreach (Collider hit in Physics.OverlapSphere(point, explosion.maxDistance, explosion.hitMask)) {
			ObjectTagger tagger = hit.GetComponent<ObjectTagger>();
			if (tagger == null) continue;
			Hitbox hitbox = hit.GetComponent<Hitbox>();
			GameEntity entity = hitbox == null ? hit.GetComponent<GameEntity>() : hitbox.GetGameEntity();
			if (entity == null || pushed.Contains(entity) || !Reaches(entity, pvp)) continue;
			float distance = Vector3.Distance(point, hit.transform.position);
			foreach (UT_Explosion.ExplosionEffect effect in explosion.effects) {
				if (!tagger.HasTagInList(effect.hitTags.ToArray())) continue;
				if (distance > effect.distance) break;
				float t = distance / effect.distance;
				var info = Damageable.DamageInfo.CreateDamageInfo(effect.damage * effect.damageCurve.Evaluate(t) * explosion.damageMult, explosion.damageType, explosion.damageTags);
				info.position = point;
				float push = effect.force * effect.forceCurve.Evaluate(t);
				if (IsProp(entity)) entity.Damage(info);
				entity.AddForce((entity.transform.position - point).normalized * push + Vector3.up * effect.upwardsForce * effect.forceCurve.Evaluate(t));
				Rigidbody body = hit.GetComponent<Rigidbody>();
				if (body != null) body.AddTorque(UnityEngine.Random.insideUnitSphere * effect.torqueMultiplier * push);
				pushed.Add(entity);
				break;
			}
		}
	}

	// the entities a replayed blast acts on here: a prop, and this machine's own player when PvP is on for it
	private static bool Reaches(GameEntity entity, bool pvp) => IsProp(entity) || (pvp && entity == ENT_Player.GetPlayer());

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
	// a blast that a replay starts here (a prop killed by a replayed blast) is not run: the sender's packet of it brings it
	private static bool Prefix() => !CallSync.Replaying;

	private static void Postfix(UT_Explosion __instance) {
		try {
			// a replayed blast is not sent back; a scene explosion that starts with its level is the scene's own, on every machine
			if (CallSync.Replaying || (ExplosionSync.InStart && !__instance.gameObject.name.EndsWith("(Clone)"))) return;
			ExplosionSync.Send(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[ExplosionSync] {ex}");
		}
	}
}
