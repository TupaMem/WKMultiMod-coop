using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// What a remote enemy shows: the barnacle tongues and the turret gun and shots. The machine that owns the enemy (its
/// AI runs here, see DenizenFire) sends the state; the others follow it and play the same visuals.
/// <para>
/// Barnacle: each tongue's tip, state (searching, reaching, grabbing, retracting), aim, latch and the eating flag.
/// Owner-only: scanning, grabbing, pulling and hurting (the grabbed player's machine receives the force and damage).
/// Turret: gun rotation, and each shot (origin, end, hit) plays the tracer and sound; the damage stays on the owner.
/// </para>
/// </summary>
public class DenizenVisualSync : Singleton<DenizenVisualSync>, ISyncModule {
	public const byte KIND_BARNACLE = 30;       // ulong key, bool eating, byte count, per tongue: pos, byte state, bool aiming, aim pos, bool latched
	public const byte KIND_BARNACLE_VOMIT = 31; // ulong key
	public const byte KIND_TURRET_AIM = 32;     // ulong key, quaternion local rotation of the gun
	public const byte KIND_TURRET_SHOT = 33;    // ulong key, origin, end, bool hit

	private const float SEND_INTERVAL = 0.1f;
	private const float REFRESH = 1f;
	private const float FOLLOW_RATE = 15f;

	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Vector3> ReachRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Vector3>("reachPoint");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Barnacle_Tongue_Core.TongueState> StateRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Barnacle_Tongue_Core.TongueState>("state");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, bool> AimingRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, bool>("isAiming");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Vector3> AimTargetRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Vector3>("aimTarget");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, bool> LatchedRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, bool>("hasLatched");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, float> SlackRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, float>("tongueSlack");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Transform> VisualRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Transform>("visualObject");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Material> MaterialRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Material>("tongueMaterial");
	private static readonly AccessTools.FieldRef<DEN_Barnacle, bool> EatingRef = AccessTools.FieldRefAccess<DEN_Barnacle, bool>("eating");
	private static readonly AccessTools.FieldRef<DEN_Turret, float> ShootTimeRef = AccessTools.FieldRefAccess<DEN_Turret, float>("shootTime");
	private static readonly AccessTools.FieldRef<DEN_Turret, float> SpreadRef = AccessTools.FieldRefAccess<DEN_Turret, float>("spreadMult");
	private static readonly AccessTools.FieldRef<DEN_Turret, bool> KnockedOverRef = AccessTools.FieldRefAccess<DEN_Turret, bool>("knockedOver");
	private static readonly MethodInfo PlayTracerMethod = AccessTools.Method(typeof(DEN_Turret), "PlayTracer");

	/// <summary>True while a remote state is being applied: its own visuals are not sent back.</summary>
	public static bool Applying { get; private set; }

	private sealed class BarnacleView {
		public bool Eating;
		public (Vector3 reach, int state, bool aiming, Vector3 aimTarget, bool latched)[] Tongues = Array.Empty<(Vector3, int, bool, Vector3, bool)>();
	}

	private readonly Dictionary<ulong, DEN_Barnacle> _barnacles = new();
	private readonly Dictionary<Barnacle_Tongue_Basic, (ulong barnacle, int index)> _tongueOwner = new();
	private readonly Dictionary<ulong, DEN_Turret> _turrets = new();
	private readonly Dictionary<ulong, BarnacleView> _barnacleViews = new();
	private readonly Dictionary<ulong, Quaternion> _gunTargets = new();
	private readonly TickTimer _sendTick = new TickTimer(SEND_INTERVAL, true);
	private readonly TickTimer _refreshTick = new TickTimer(REFRESH, true);

	public string ModuleName => "DenizenVisualSync";
	public bool IsEnabled { get; set; } = true;

	private DenizenVisualSync() { }

	public void OnResetMap() {
		_barnacles.Clear();
		_tongueOwner.Clear();
		_turrets.Clear();
		_barnacleViews.Clear();
		_gunTargets.Clear();
	}

	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	internal static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));

	/// <summary>The enemy's AI runs on another machine (its state arrives in packets).</summary>
	internal static bool IsRemote(AIGameEntity enemy) => enemy != null && enemy.disableAI;

	public void SyncUpdate(float deltaTime) {
		if (_refreshTick.TryTick()) Refresh();
		bool send = _sendTick.TryTick() && MPCore.CanSync;
		foreach (var kv in _barnacles) {
			var barnacle = kv.Value;
			if (barnacle == null || barnacle.dead || IsRemote(barnacle) || !send) continue;
			SendBarnacle(kv.Key, barnacle);
		}
		foreach (var kv in _turrets) {
			var turret = kv.Value;
			if (turret == null || turret.dead) continue;
			if (IsRemote(turret)) continue;
			if (send) SendTurretAim(kv.Key, turret);
		}
		// remote turrets: the gun turns toward the owner's aim
		float k = 1f - Mathf.Exp(-FOLLOW_RATE * deltaTime);
		foreach (var kv in _turrets) {
			var turret = kv.Value;
			if (turret == null || !IsRemote(turret) || !_gunTargets.TryGetValue(kv.Key, out var target)) continue;
			if (turret.turretGun == null) continue;
			turret.turretGun.localRotation = Quaternion.Slerp(turret.turretGun.localRotation, target, k);
		}
		// remote barnacles: the eating flag follows the owner
		foreach (var kv in _barnacles) {
			var barnacle = kv.Value;
			if (barnacle == null || !IsRemote(barnacle) || !_barnacleViews.TryGetValue(kv.Key, out var view)) continue;
			EatingRef(barnacle) = view.Eating;
		}
	}

	private void Refresh() {
		_barnacles.Clear();
		_tongueOwner.Clear();
		foreach (var barnacle in UnityEngine.Object.FindObjectsOfType<DEN_Barnacle>(true)) {
			ulong key = KeyOf(barnacle);
			_barnacles[key] = barnacle;
			if (barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic) {
				for (int i = 0; i < basic.tongues.Count; i++) {
					if (basic.tongues[i] != null) _tongueOwner[basic.tongues[i]] = (key, i);
				}
			}
		}
		_turrets.Clear();
		foreach (var turret in UnityEngine.Object.FindObjectsOfType<DEN_Turret>(true)) _turrets[KeyOf(turret)] = turret;
	}

	private static void SendBarnacle(ulong key, DEN_Barnacle barnacle) {
		if (!(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BARNACLE);
		writer.Put(key);
		writer.Put(EatingRef(barnacle));
		int count = Math.Min(basic.tongues.Count, 8);
		writer.Put((byte)count);
		for (int i = 0; i < count; i++) {
			var t = basic.tongues[i];
			writer.Put(ReachRef(t));
			writer.Put((byte)StateRef(t));
			writer.Put(AimingRef(t));
			writer.Put(AimTargetRef(t));
			writer.Put(LatchedRef(t));
		}
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	private static void SendTurretAim(ulong key, DEN_Turret turret) {
		if (turret.turretGun == null) return;
		var q = turret.turretGun.localRotation;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_TURRET_AIM);
		writer.Put(key);
		writer.Put(q.x);
		writer.Put(q.y);
		writer.Put(q.z);
		writer.Put(q.w);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	internal static void SendTurretShot(DEN_Turret turret, Vector3 origin, Vector3 end, bool hit) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_TURRET_SHOT);
		writer.Put(KeyOf(turret));
		writer.Put(origin);
		writer.Put(end);
		writer.Put(hit);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	internal static void SendVomit(DEN_Barnacle barnacle) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BARNACLE_VOMIT);
		writer.Put(KeyOf(barnacle));
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	/// <summary>A tongue of a remote barnacle: its visuals follow the owner's state. Returns true if it was handled.</summary>
	internal bool FollowTongue(Barnacle_Tongue_Basic tongue) {
		if (!_tongueOwner.TryGetValue(tongue, out var map)) {
			// a tongue not mapped yet (the barnacle appeared since the last refresh): hold still rather than run the owner's AI here
			var unmapped = tongue.tongue != null ? tongue.tongue.GetComponentInParent<DEN_Barnacle>() : null;
			return unmapped != null && IsRemote(unmapped);
		}
		if (!_barnacles.TryGetValue(map.barnacle, out var barnacle) || barnacle == null || !IsRemote(barnacle)) return false;
		if (!_barnacleViews.TryGetValue(map.barnacle, out var view) || map.index >= view.Tongues.Length) return true;
		var target = view.Tongues[map.index];
		float dt = Time.deltaTime;
		float k = 1f - Mathf.Exp(-FOLLOW_RATE * dt);
		var reach = ReachRef(tongue);
		reach = Vector3.Distance(reach, target.reach) > 5f ? target.reach : Vector3.Lerp(reach, target.reach, k);
		ReachRef(tongue) = reach;
		StateRef(tongue) = (Barnacle_Tongue_Core.TongueState)target.state;
		AimingRef(tongue) = target.aiming;
		AimTargetRef(tongue) = target.aimTarget;
		LatchedRef(tongue) = target.latched;

		// the same visuals as the owner's tongue: the tip, its length and the slack
		var visual = VisualRef(tongue);
		var material = MaterialRef(tongue);
		var basic = barnacle.tongueInterface as Barnacle_Tongue_Interface_Module_Basic;
		float wiggle = basic != null ? basic.tongueWiggle : 0.1f;
		float gravity = basic != null ? basic.tongueGravity : 1f;
		var pos = visual.position;
		if (reach - pos != Vector3.zero) visual.rotation = Quaternion.LookRotation(reach - pos);
		float dist = Vector3.Distance(pos, reach);
		visual.localScale = new Vector3(1f, 1f, dist);
		material.SetFloat("_Wiggle", wiggle * dist * 0.25f);
		material.SetFloat("_Length", dist);
		float slack = Mathf.Lerp(SlackRef(tongue), dist * gravity, dt);
		SlackRef(tongue) = slack;
		material.SetFloat("_Slack", slack);
		return true;
	}

	/// <summary>Remote shot: the tracer and the sound. The damage was dealt by the owner.</summary>
	private static void PlayRemoteShot(DEN_Turret turret, Vector3 origin, Vector3 end, bool hit) {
		turret.clipHandler?.PlaySound("turret:shoot");
		PlayTracerMethod?.Invoke(turret, new object[] { origin, end, 100f, hit });
	}

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			if (senderId == MPSteamworks.UserSteamId) return;
			ulong key = reader.GetULong();
			if (kind == KIND_BARNACLE) {
				var view = new BarnacleView { Eating = reader.GetBool() };
				int count = reader.GetByte();
				var tongues = new (Vector3, int, bool, Vector3, bool)[count];
				for (int i = 0; i < count; i++) {
					var reach = reader.GetVector3();
					int state = reader.GetByte();
					bool aiming = reader.GetBool();
					var aim = reader.GetVector3();
					bool latched = reader.GetBool();
					tongues[i] = (reach, state, aiming, aim, latched);
				}
				view.Tongues = tongues;
				_barnacleViews[key] = view;
				return;
			}
			if (kind == KIND_BARNACLE_VOMIT) {
				if (_barnacles.TryGetValue(key, out var barnacle) && barnacle != null) {
					Applying = true;
					try { barnacle.Vomit(); } finally { Applying = false; }
				}
				return;
			}
			if (kind == KIND_TURRET_AIM) {
				_gunTargets[key] = new Quaternion(reader.GetFloat(), reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
				return;
			}
			if (kind == KIND_TURRET_SHOT) {
				var origin = reader.GetVector3();
				var end = reader.GetVector3();
				bool hit = reader.GetBool();
				if (_turrets.TryGetValue(key, out var turret) && turret != null) PlayRemoteShot(turret, origin, end, hit);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[DenizenVisualSync] packet {kind}: {ex}");
		}
	}
}

/// <summary>Remote turret: the gun and the shots come from the owner.</summary>
[HarmonyPatch(typeof(DEN_Turret), "FixedUpdate")]
public static class Patch_DenizenVisual_TurretFixedUpdate {
	private static bool Prefix(DEN_Turret __instance) => !DenizenVisualSync.IsRemote(__instance);
}

/// <summary>Owner shot: the vanilla shot, plus the event that lets the others draw the tracer.</summary>
[HarmonyPatch(typeof(DEN_Turret), nameof(DEN_Turret.Shoot))]
public static class Patch_DenizenVisual_TurretShoot {
	private static bool Prefix(DEN_Turret __instance) {
		if (DenizenVisualSync.IsRemote(__instance)) return false;
		try {
			ShootOnce(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[DenizenVisualSync] turret shot: {ex}");
		}
		return false;
	}

	private static void ShootOnce(DEN_Turret turret) {
		ShootTimeRef(turret) = 0f;
		turret.clipHandler?.PlaySound("turret:shoot");
		var barrel = turret.turretBarrel;
		Vector3 origin = barrel.position;
		Vector3 direction = barrel.forward + UnityEngine.Random.insideUnitSphere * turret.bulletSpread * SpreadRef(turret);
		Vector3 end;
		bool hit = Physics.Raycast(origin, direction, out var hitInfo, turret.maxRange, turret.shootMask);
		if (hit) {
			end = hitInfo.point;
			if (ObjectTagger.TagCheck(hitInfo.collider.gameObject, new string[1] { "Damageable" })) {
				Damageable component = hitInfo.collider.GetComponent<Damageable>();
				if (component != null) {
					if (!KnockedOverRef(turret)) {
						Damageable.DamageInfo damageInfo = Damageable.DamageInfo.CreateDamageInfo(turret.damage, turret.damageType);
						damageInfo.sourceEntity = turret;
						damageInfo.position = hitInfo.point;
						damageInfo.tags.Add("bullet");
						component.Damage(damageInfo);
					}
					GameEntity component2 = hitInfo.collider.GetComponent<GameEntity>();
					if (component2 != null) component2.AddForce(direction.normalized * 0.1f, "denizen");
				}
			}
		} else {
			end = barrel.position + barrel.forward * turret.maxRange;
		}
		DenizenVisualSync.SendTurretShot(turret, origin, end, hit);
		PlayTracerLocal(turret, origin, end, hit);
	}

	private static void PlayTracerLocal(DEN_Turret turret, Vector3 origin, Vector3 end, bool hit) {
		var method = AccessTools.Method(typeof(DEN_Turret), "PlayTracer");
		method?.Invoke(turret, new object[] { origin, end, 100f, hit });
	}

	private static readonly AccessTools.FieldRef<DEN_Turret, float> ShootTimeRef = AccessTools.FieldRefAccess<DEN_Turret, float>("shootTime");
	private static readonly AccessTools.FieldRef<DEN_Turret, float> SpreadRef = AccessTools.FieldRefAccess<DEN_Turret, float>("spreadMult");
	private static readonly AccessTools.FieldRef<DEN_Turret, bool> KnockedOverRef = AccessTools.FieldRefAccess<DEN_Turret, bool>("knockedOver");
}

/// <summary>A barnacle tongue on this machine follows the owner while the barnacle is remote.</summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), "Update")]
public static class Patch_DenizenVisual_TongueUpdate {
	private static bool Prefix(Barnacle_Tongue_Basic __instance) => !DenizenVisualSync.Instance.FollowTongue(__instance);
}

/// <summary>Only the owner's barnacle hurts what it holds and reaches for targets.</summary>
[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.HurtHeld))]
public static class Patch_DenizenVisual_BarnacleHurt {
	private static bool Prefix(DEN_Barnacle __instance) => !DenizenVisualSync.IsRemote(__instance);
}

[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.ReachTongues))]
public static class Patch_DenizenVisual_BarnacleReach {
	private static bool Prefix(DEN_Barnacle __instance) => !DenizenVisualSync.IsRemote(__instance);
}

/// <summary>The owner's vomit is shown on the others.</summary>
[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.Vomit))]
public static class Patch_DenizenVisual_BarnacleVomit {
	private static void Postfix(DEN_Barnacle __instance) {
		if (!DenizenVisualSync.Applying && !DenizenVisualSync.IsRemote(__instance)) DenizenVisualSync.SendVomit(__instance);
	}
}

/// <summary>Barnacle polyps are placed from the run's stream, so every machine grows them in the same places.</summary>
public static class PolypRandom {
	internal static PcgRandom Rng;
	public static int RangeInt(int min, int max) => Rng.NextRange(min, max);
	public static Vector3 OnUnitSphere() => Rng.OnUnitSphere();
}

[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.SpawnPolyps))]
public static class Patch_DenizenVisual_Polyps {
	private static void Prefix(Transform transform) => PolypRandom.Rng = CL_GameManager.GetSeededRandom(transform);

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		foreach (var ins in instructions) {
			if (ins.operand is MethodInfo mi && mi.DeclaringType == typeof(UnityEngine.Random)) {
				if (mi.Name == "Range") ins.operand = AccessTools.Method(typeof(PolypRandom), nameof(PolypRandom.RangeInt));
				else if (mi.Name == "get_onUnitSphere") ins.operand = AccessTools.Method(typeof(PolypRandom), nameof(PolypRandom.OnUnitSphere));
			}
			yield return ins;
		}
	}
}
