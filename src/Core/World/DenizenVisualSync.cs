using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// What a remote enemy shows: the barnacle tongues and the turret gun and shots. The machine that owns the enemy (its
/// AI runs here, see DenizenFire) sends the state; the others follow it and play the same visuals.
/// <para>
/// Barnacle: each tongue's tip, state (searching, reaching, grabbing, retracting), aim, latch and the eating flag.
/// The owner scans and aims (at the nearest player, remote players included) but does not grab remote players. A player
/// touched by a tongue is grabbed on his own machine (he is pulled and hurt there) and sends Grab; the owner draws that
/// tongue to him until his Release. A copy of a remote barnacle grabs the local player the same way.
/// Turret: gun rotation, and each shot (origin, end, hit) plays the tracer and sound; the damage stays on the owner.
/// </para>
/// </summary>
public class DenizenVisualSync : Singleton<DenizenVisualSync>, ISyncModule {
	public const byte KIND_BARNACLE = 30;       // ulong key, bool eating, byte count, per tongue: pos, byte state, bool aiming, aim pos, bool latched
	public const byte KIND_BARNACLE_VOMIT = 31; // ulong key
	public const byte KIND_TURRET_AIM = 32;     // ulong key, quaternion local rotation of the gun
	public const byte KIND_TURRET_SHOT = 33;    // ulong key, origin, end, bool hit
	public const byte KIND_BARNACLE_GRAB = 35;    // sent by the grabbed player: ulong barnacle key, byte tongue index
	public const byte KIND_BARNACLE_RELEASE = 36; // sent by the grabbed player: ulong barnacle key, byte tongue index

	private const float SEND_INTERVAL = 0.1f;
	private const float REFRESH = 1f;
	private const float FOLLOW_RATE = 15f;
	// a state is sent when it changed, or once a second as a heartbeat (the receivers' takeover timeout is 2 s)
	private const float HEARTBEAT = 1f;
	private const float REACH_EPS = 0.05f;  // metres a tongue tip moved since the last send
	private const float AIM_EPS = 0.5f;     // degrees the turret gun turned since the last send
	private const float AIM_CONE = 60f;   // degrees around the tongue, as in the vanilla FindTarget
	// scan ranges: a held player further away ends the hold (the vanilla grab retracts at the same distance)
	private const float HOLD_RANGE = 2f;
	// shortcut: a copy ignores touches for this long after its player let go, so an older owner packet cannot grab again; tune in game
	private const float REGRAB_DELAY = 0.5f;

	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Vector3> ReachRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Vector3>("reachPoint");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Barnacle_Tongue_Core.TongueState> StateRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Barnacle_Tongue_Core.TongueState>("state");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, bool> AimingRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, bool>("isAiming");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Vector3> AimTargetRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Vector3>("aimTarget");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, bool> LatchedRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, bool>("hasLatched");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, float> SlackRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, float>("tongueSlack");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Transform> VisualRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Transform>("visualObject");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Material> MaterialRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Material>("tongueMaterial");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, GameEntity> GrabbedRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, GameEntity>("grabbedEntity");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, Vector3> GrabLocalRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, Vector3>("grabbedLocalPosition");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, float> PullRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, float>("pullStrength");
	private static readonly AccessTools.FieldRef<RemotePlayer, Vector3> RemoteVelocityRef = AccessTools.FieldRefAccess<RemotePlayer, Vector3>("_velocity");
	private static readonly AccessTools.FieldRef<Barnacle_Tongue_Basic, CL_Handhold> HandholdRef = AccessTools.FieldRefAccess<Barnacle_Tongue_Basic, CL_Handhold>("tongueHandhold");
	private static readonly AccessTools.FieldRef<DEN_Barnacle, bool> EatingRef = AccessTools.FieldRefAccess<DEN_Barnacle, bool>("eating");
	private static readonly AccessTools.FieldRef<DEN_Turret, float> ShootTimeRef = AccessTools.FieldRefAccess<DEN_Turret, float>("shootTime");
	private static readonly AccessTools.FieldRef<DEN_Turret, float> SpreadRef = AccessTools.FieldRefAccess<DEN_Turret, float>("spreadMult");
	private static readonly AccessTools.FieldRef<DEN_Turret, bool> KnockedOverRef = AccessTools.FieldRefAccess<DEN_Turret, bool>("knockedOver");
	private static readonly MethodInfo PlayTracerMethod = AccessTools.Method(typeof(DEN_Turret), "PlayTracer");

	// the aim chosen by BeginFindTarget for the FindTarget call in progress; the IL of FindTarget reads it
	private static Transform _aimTransform;
	private static Vector3 _aimVelocity;
	private static bool _aimSelected;

	/// <summary>True while a remote state is being applied: its own visuals are not sent back.</summary>
	public static bool Applying { get; private set; }

	/// <summary>What the last barnacle packet of an owned barnacle carried.</summary>
	private sealed class SentBarnacle {
		public float Time;
		public bool Eating;
		public int Count;
		public readonly Vector3[] Reach = new Vector3[8];
		public readonly int[] State = new int[8];
		public readonly Vector3[] Aim = new Vector3[8];
	}

	private sealed class BarnacleView {
		public bool Eating;
		public (Vector3 reach, int state, bool aiming, Vector3 aimTarget, bool latched)[] Tongues = Array.Empty<(Vector3, int, bool, Vector3, bool)>();
	}

	private readonly Dictionary<ulong, DEN_Barnacle> _barnacles = new();
	private readonly Dictionary<Barnacle_Tongue_Basic, (ulong barnacle, int index)> _tongueOwner = new();
	private readonly Dictionary<ulong, DEN_Turret> _turrets = new();
	private readonly Dictionary<ulong, BarnacleView> _barnacleViews = new();
	private readonly Dictionary<ulong, Quaternion> _gunTargets = new();
	private readonly Dictionary<ulong, SentBarnacle> _sentBarnacles = new();
	private readonly Dictionary<ulong, (Quaternion q, float time)> _turretSent = new();
	// owner: tongue -> the remote player it holds (drawn to him until his Release)
	private readonly Dictionary<Barnacle_Tongue_Basic, IDType> _remoteHolds = new();
	// copy: tongues that hold the local player (the vanilla pull and bite run here)
	private readonly HashSet<Barnacle_Tongue_Basic> _localHolds = new();
	// copy: when the local player last let go of a tongue
	private readonly Dictionary<Barnacle_Tongue_Basic, float> _releasedAt = new();
	private readonly TickTimer _sendTick = new TickTimer(SEND_INTERVAL, true, staggered: true);
	private readonly TickTimer _refreshTick = new TickTimer(REFRESH, true, staggered: true);

	public string ModuleName => "DenizenVisualSync";
	public bool IsEnabled { get; set; } = true;

	private DenizenVisualSync() { }

	public void OnResetMap() {
		_barnacles.Clear();
		_tongueOwner.Clear();
		_turrets.Clear();
		_barnacleViews.Clear();
		_gunTargets.Clear();
		_sentBarnacles.Clear();
		_turretSent.Clear();
		_remoteHolds.Clear();
		_localHolds.Clear();
		_releasedAt.Clear();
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
			if (BarnacleChanged(kv.Key, barnacle)) SendBarnacle(kv.Key, barnacle);
		}
		foreach (var kv in _turrets) {
			var turret = kv.Value;
			if (turret == null || turret.dead) continue;
			if (IsRemote(turret)) continue;
			if (send && TurretAimChanged(kv.Key, turret)) SendTurretAim(kv.Key, turret);
		}
		// remote turrets: the gun turns toward the owner's aim
		float k = 1f - Mathf.Exp(-FOLLOW_RATE * deltaTime);
		foreach (var kv in _turrets) {
			var turret = kv.Value;
			if (turret == null || !IsRemote(turret) || !_gunTargets.TryGetValue(kv.Key, out var target)) continue;
			if (turret.turretGun == null) continue;
			turret.turretGun.localRotation = Quaternion.Slerp(turret.turretGun.localRotation, target, k);
		}
		// remote barnacles: the eating flag follows the owner, and the bite on the player this machine holds
		foreach (var kv in _barnacles) {
			var barnacle = kv.Value;
			if (barnacle == null || !IsRemote(barnacle) || !_barnacleViews.TryGetValue(kv.Key, out var view)) continue;
			EatingRef(barnacle) = view.Eating || HoldsLocal(barnacle);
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

	/// <summary>
	/// True when the barnacle's state differs from the last one sent, or the heartbeat is due. The state is recorded here,
	/// since the caller sends it right away.
	/// </summary>
	private bool BarnacleChanged(ulong key, DEN_Barnacle barnacle) {
		if (!(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return false;
		bool eating = EatingRef(barnacle) || HoldsRemote(basic);
		int count = Math.Min(basic.tongues.Count, 8);
		float now = Time.unscaledTime;
		if (_sentBarnacles.TryGetValue(key, out var last)) {
			bool changed = now - last.Time >= HEARTBEAT || last.Count != count || last.Eating != eating;
			for (int i = 0; !changed && i < count; i++) {
				var t = basic.tongues[i];
				if (Vector3.Distance(ReachRef(t), last.Reach[i]) > REACH_EPS || (int)StateRef(t) != last.State[i]
					|| (AimingRef(t) && Vector3.Distance(AimTargetRef(t), last.Aim[i]) > REACH_EPS)) changed = true;
			}
			if (!changed) return false;
		} else {
			last = new SentBarnacle();
			_sentBarnacles[key] = last;
		}
		last.Time = now;
		last.Eating = eating;
		last.Count = count;
		for (int i = 0; i < count; i++) {
			var t = basic.tongues[i];
			last.Reach[i] = ReachRef(t);
			last.State[i] = (int)StateRef(t);
			last.Aim[i] = AimTargetRef(t);
		}
		return true;
	}

	/// <summary>True when the gun turned since the last aim sent, or the heartbeat is due.</summary>
	private bool TurretAimChanged(ulong key, DEN_Turret turret) {
		if (turret.turretGun == null) return false;
		var q = turret.turretGun.localRotation;
		float now = Time.unscaledTime;
		if (_turretSent.TryGetValue(key, out var last) && now - last.time < HEARTBEAT && Quaternion.Angle(q, last.q) <= AIM_EPS)
			return false;
		_turretSent[key] = (q, now);
		return true;
	}

	private void SendBarnacle(ulong key, DEN_Barnacle barnacle) {
		if (!(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BARNACLE);
		writer.Put(key);
		writer.Put(EatingRef(barnacle) || HoldsRemote(basic));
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

	/// <summary>A grab or a release of a tongue: the owner and the others need it, so it is reliable.</summary>
	private static void SendTongueEvent(byte kind, ulong key, int index) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(kind);
		writer.Put(key);
		writer.Put((byte)index);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	private bool HoldsRemote(Barnacle_Tongue_Interface_Module_Basic basic) {
		foreach (var tongue in basic.tongues) {
			if (tongue != null && _remoteHolds.ContainsKey(tongue)) return true;
		}
		return false;
	}

	/// <summary>True while a tongue of this (remote) barnacle holds the player of this machine.</summary>
	internal bool HoldsLocal(DEN_Barnacle barnacle) {
		foreach (var tongue in _localHolds) {
			if (_tongueOwner.TryGetValue(tongue, out var map) && _barnacles.TryGetValue(map.barnacle, out var owner) && owner == barnacle) return true;
		}
		return false;
	}

	/// <summary>The tongue's Update. Returns true when the vanilla Update must not run on this machine.</summary>
	internal bool TongueUpdate(Barnacle_Tongue_Basic tongue) {
		if (_localHolds.Contains(tongue)) {
			// the vanilla pull and bite run here while the local player is held, until he is let go (here or by the owner)
			bool ownerLetGo = OwnerLetGo(tongue);
			if (GrabbedRef(tongue) != null && !ownerLetGo) return false;
			if (GrabbedRef(tongue) != null) tongue.Retract();
			EndLocalHold(tongue);
		}
		if (_remoteHolds.TryGetValue(tongue, out var holder) && DrawHeld(tongue, holder)) return true;
		if (TryGrabLocal(tongue)) return false;
		return FollowTongue(tongue);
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
		float k = 1f - Mathf.Exp(-FOLLOW_RATE * Time.deltaTime);
		var reach = ReachRef(tongue);
		reach = Vector3.Distance(reach, target.reach) > 5f ? target.reach : Vector3.Lerp(reach, target.reach, k);
		ReachRef(tongue) = reach;
		StateRef(tongue) = (Barnacle_Tongue_Core.TongueState)target.state;
		AimingRef(tongue) = target.aiming;
		AimTargetRef(tongue) = target.aimTarget;
		LatchedRef(tongue) = target.latched;
		DrawTip(tongue, barnacle, reach);
		return true;
	}

	/// <summary>The tongue's visuals from its origin to a tip: the same as the owner's tongue (length, wiggle, slack).</summary>
	private static void DrawTip(Barnacle_Tongue_Basic tongue, DEN_Barnacle barnacle, Vector3 reach) {
		var visual = VisualRef(tongue);
		var material = MaterialRef(tongue);
		var basic = barnacle.tongueInterface as Barnacle_Tongue_Interface_Module_Basic;
		float wiggle = basic != null ? basic.tongueWiggle : 0.1f;
		float gravity = basic != null ? basic.tongueGravity : 1f;
		float dt = Time.deltaTime;
		var pos = visual.position;
		if (reach - pos != Vector3.zero) visual.rotation = Quaternion.LookRotation(reach - pos);
		float dist = Vector3.Distance(pos, reach);
		visual.localScale = new Vector3(1f, 1f, dist);
		material.SetFloat("_Wiggle", wiggle * dist * 0.25f);
		material.SetFloat("_Length", dist);
		float slack = Mathf.Lerp(SlackRef(tongue), dist * gravity, dt);
		SlackRef(tongue) = slack;
		material.SetFloat("_Slack", slack);
	}

	/// <summary>
	/// Owner: a remote player holds the tongue, so it is drawn to him and its AI waits. False when the hold has ended
	/// (he is gone, or too far, or the barnacle is dead); the vanilla Update then retracts the tongue.
	/// </summary>
	private bool DrawHeld(Barnacle_Tongue_Basic tongue, IDType holder) {
		if (!_tongueOwner.TryGetValue(tongue, out var map) || !_barnacles.TryGetValue(map.barnacle, out var barnacle) || barnacle == null
			|| barnacle.dead || IsRemote(barnacle) || !(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)
			|| !RPManager.Instance.Players.TryGetValue(holder, out var container) || container.PlayerObject == null || container.IsDead) {
			_remoteHolds.Remove(tongue);
			return false;
		}
		Vector3 point = container.PlayerObject.transform.position + Vector3.up * 0.5f;
		if (Vector3.Distance(point, tongue.tongue.position) > basic.scanDistance * HOLD_RANGE) {
			_remoteHolds.Remove(tongue);
			return false;
		}
		ReachRef(tongue) = point;
		StateRef(tongue) = Barnacle_Tongue_Core.TongueState.grabbing;
		DrawTip(tongue, barnacle, point);
		return true;
	}

	/// <summary>
	/// Copy of a remote barnacle: a reaching tongue that touches the local player grabs him here, because the owner does not
	/// grab remote players. True when it grabbed.
	/// </summary>
	private bool TryGrabLocal(Barnacle_Tongue_Basic tongue) {
		if (!_tongueOwner.TryGetValue(tongue, out var map) || !_barnacles.TryGetValue(map.barnacle, out var barnacle) || barnacle == null || barnacle.dead || !IsRemote(barnacle)) return false;
		if (!_barnacleViews.TryGetValue(map.barnacle, out var view) || map.index >= view.Tongues.Length) return false;
		if (view.Tongues[map.index].state != (int)Barnacle_Tongue_Core.TongueState.reaching) return false;
		if (_releasedAt.TryGetValue(tongue, out float released) && Time.time - released < REGRAB_DELAY) return false;
		var player = ENT_Player.GetPlayer();
		if (player == null || player.IsDead() || !(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return false;
		Vector3 from = tongue.tongue.position;
		Vector3 delta = ReachRef(tongue) - from;
		float length = delta.magnitude;
		if (length <= 0f) return false;
		foreach (var hit in Physics.RaycastAll(from, delta / length, length, basic.playerMask)) {
			if (hit.collider.GetComponent<GameEntity>() != player) continue;
			if (!GrabLocal(tongue, barnacle, player, hit)) return false;
			SendTongueEvent(KIND_BARNACLE_GRAB, map.barnacle, map.index);
			return true;
		}
		return false;
	}

	/// <summary>The vanilla grab, applied to the local player on this machine. False when the tongue does not hold him.</summary>
	private bool GrabLocal(Barnacle_Tongue_Basic tongue, DEN_Barnacle barnacle, ENT_Player player, RaycastHit hit) {
		PullRef(tongue) = 0f;
		StateRef(tongue) = Barnacle_Tongue_Core.TongueState.grabbing;
		var info = Damageable.DamageInfo.CreateDamageInfo(tongue.hitDamage, tongue.hitDamageSource);
		info.intensity = tongue.hitIntensity;
		info.position = hit.point;
		info.sourceEntity = barnacle;
		player.Damage(info);
		barnacle.clipHandler.PlaySound("barnacle:grabbed-object");
		barnacle.OnGrab();
		if (!tongue.grabOnHit) {
			// touch only: the vanilla tongue lets go at once, and so does the owner's tongue (nothing is sent)
			_releasedAt[tongue] = Time.time;
			tongue.Retract();
			return false;
		}
		GrabbedRef(tongue) = player;
		GrabLocalRef(tongue) = hit.collider.transform.InverseTransformPoint(hit.point);
		if (tongue.dropPlayerOnHit) player.DropHang(0.4f, 1f, cooldownOnlyOnHangingHands: false, "drop", canResist: true);
		_localHolds.Add(tongue);
		return true;
	}

	/// <summary>A copy: the owner's tongue is retracting or searching again, so it has let go of the player (cut, or retracted).</summary>
	private bool OwnerLetGo(Barnacle_Tongue_Basic tongue) {
		if (!_tongueOwner.TryGetValue(tongue, out var map) || !_barnacleViews.TryGetValue(map.barnacle, out var view) || map.index >= view.Tongues.Length) return false;
		int state = view.Tongues[map.index].state;
		return state == (int)Barnacle_Tongue_Core.TongueState.retracting || state == (int)Barnacle_Tongue_Core.TongueState.searching;
	}

	/// <summary>Owner: the tongue retracted (let go, cut), so the remote player it held is let go too.</summary>
	internal void OnTongueRetract(Barnacle_Tongue_Basic tongue) => _remoteHolds.Remove(tongue);

	/// <summary>
	/// The grab ends: the tongue's handhold gets its default multipliers back. The vanilla PullTarget sets jumpMult to 0 while the
	/// player is above the tongue, and only the next pull restores it (the reaching branch resets climbMult alone), so jumping
	/// stayed blocked when the player took hold of the tongue again.
	/// </summary>
	internal static void ResetHandhold(Barnacle_Tongue_Basic tongue) {
		var handhold = HandholdRef(tongue);
		if (handhold == null) return;
		handhold.climbMult = 1f;
		handhold.jumpMult = 1f;
	}

	private void EndLocalHold(Barnacle_Tongue_Basic tongue) {
		_localHolds.Remove(tongue);
		_releasedAt[tongue] = Time.time;
		if (_tongueOwner.TryGetValue(tongue, out var map)) SendTongueEvent(KIND_BARNACLE_RELEASE, map.barnacle, map.index);
	}

	/// <summary>
	/// The tongue's scan. True skips it: a copy never scans (TryGrabLocal does its check), and the owner skips a remote player,
	/// whose machine grabs him.
	/// </summary>
	internal bool SkipScan(Barnacle_Tongue_Basic tongue) {
		if (!_tongueOwner.TryGetValue(tongue, out var map) || !_barnacles.TryGetValue(map.barnacle, out var barnacle) || barnacle == null) return false;
		if (IsRemote(barnacle)) return true;
		if (!(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return false;
		return Physics.Linecast(tongue.tongue.position, ReachRef(tongue), out var hit, basic.playerMask) && hit.collider.GetComponentInParent<RemotePlayer>() != null;
	}

	/// <summary>Owner: a player's machine grabbed him with one of our tongues. The tongue is drawn to him until his release.</summary>
	private void OnRemoteGrab(IDType holder, ulong key, int index) {
		var tongue = OwnedTongue(key, index);
		if (tongue == null || _remoteHolds.ContainsKey(tongue) || !RPManager.Instance.Players.ContainsKey(holder)) return;
		_remoteHolds[tongue] = holder;
		StateRef(tongue) = Barnacle_Tongue_Core.TongueState.grabbing;
	}

	/// <summary>Owner: the player let go, so the tongue retracts as in the vanilla game.</summary>
	private void OnRemoteRelease(IDType holder, ulong key, int index) {
		var tongue = OwnedTongue(key, index);
		if (tongue == null || !_remoteHolds.TryGetValue(tongue, out var held) || held != holder) return;
		_remoteHolds.Remove(tongue);
		tongue.Retract();
	}

	/// <summary>A tongue of a barnacle whose AI runs on this machine, or null.</summary>
	private Barnacle_Tongue_Basic OwnedTongue(ulong key, int index) {
		if (!_barnacles.TryGetValue(key, out var barnacle) || barnacle == null || barnacle.dead || IsRemote(barnacle)) return null;
		if (!(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic) || index < 0 || index >= basic.tongues.Count) return null;
		return basic.tongues[index];
	}

	/// <summary>
	/// Before FindTarget: the owner aims at the nearest player within the tongue's scan range and cone, remote players included.
	/// The vanilla FindTarget only sees the local player; its IL reads the choice through AimTransform and AimVelocity.
	/// </summary>
	internal static void BeginFindTarget(Barnacle_Tongue_Basic tongue) {
		_aimSelected = false;
		var barnacle = tongue.tongue != null ? tongue.tongue.GetComponentInParent<DEN_Barnacle>() : null;
		if (barnacle == null || IsRemote(barnacle) || !(barnacle.tongueInterface is Barnacle_Tongue_Interface_Module_Basic basic)) return;
		Vector3 origin = tongue.tongue.position;
		Vector3 forward = tongue.aimEye != null ? tongue.aimEye.forward : tongue.tongue.forward;
		Transform best = null;
		Vector3 bestVelocity = Vector3.zero;
		float bestDistance = float.MaxValue;
		void Consider(Transform target, Vector3 velocity) {
			float distance = Vector3.Distance(target.position, origin);
			if (distance >= basic.scanDistance || distance >= bestDistance) return;
			Vector3 lead = target.position + velocity * tongue.velocityLead - origin;
			if (Vector3.Angle(forward, lead.normalized) >= AIM_CONE) return;
			best = target;
			bestVelocity = velocity;
			bestDistance = distance;
		}
		var local = ENT_Player.playerObject;
		if (local != null) Consider(local.transform, local.cCon.velocity);
		foreach (var container in RPManager.Instance.Players.Values) {
			var obj = container?.PlayerObject;
			if (obj == null || container.IsDead || !obj.activeInHierarchy) continue;
			Consider(obj.transform, container.remotePlayer != null ? RemoteVelocityRef(container.remotePlayer) : Vector3.zero);
		}
		// nobody in the cone: the vanilla choice (the local player, which the vanilla code then checks itself)
		if (best == null) return;
		_aimSelected = true;
		_aimTransform = best;
		_aimVelocity = bestVelocity;
	}

	internal static void EndFindTarget() {
		_aimSelected = false;
		_aimTransform = null;
	}

	/// <summary>Replaces ENT_Player.playerObject.transform in FindTarget.</summary>
	public static Transform AimTransform() => _aimSelected ? _aimTransform : (ENT_Player.playerObject != null ? ENT_Player.playerObject.transform : null);

	/// <summary>Replaces ENT_Player.playerObject.cCon.velocity in FindTarget.</summary>
	public static Vector3 AimVelocity() => _aimSelected ? _aimVelocity : ENT_Player.playerObject.cCon.velocity;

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
			if (kind == KIND_BARNACLE_GRAB) {
				OnRemoteGrab(senderId, key, reader.GetByte());
				return;
			}
			if (kind == KIND_BARNACLE_RELEASE) {
				OnRemoteRelease(senderId, key, reader.GetByte());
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

/// <summary>
/// A barnacle tongue's Update: a copy follows the owner, except the tongue that holds the local player; the owner's tongue
/// waits while a remote player holds it.
/// </summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), "Update")]
public static class Patch_DenizenVisual_TongueUpdate {
	private static bool Prefix(Barnacle_Tongue_Basic __instance) => !DenizenVisualSync.Instance.TongueUpdate(__instance);
}

/// <summary>The owner's tongue retracts (let go or cut): its remote hold ends, and the grabbed player's copy sees it in the state.</summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), nameof(Barnacle_Tongue_Basic.Retract))]
public static class Patch_DenizenVisual_TongueRetract {
	private static void Postfix(Barnacle_Tongue_Basic __instance) {
		DenizenVisualSync.ResetHandhold(__instance);
		DenizenVisualSync.Instance.OnTongueRetract(__instance);
	}
}

/// <summary>A dropped tongue (its barnacle died, or the grab was dropped) ends the grab the same way.</summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), nameof(Barnacle_Tongue_Basic.DropTarget))]
public static class Patch_DenizenVisual_TongueDrop {
	private static void Postfix(Barnacle_Tongue_Basic __instance) => DenizenVisualSync.ResetHandhold(__instance);
}

/// <summary>The owner's scan skips a remote player: his machine grabs him.</summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), "ScanForHitEntity")]
public static class Patch_DenizenVisual_TongueScan {
	private static bool Prefix(Barnacle_Tongue_Basic __instance) => !DenizenVisualSync.Instance.SkipScan(__instance);
}

/// <summary>
/// The owner's tongue aims at the nearest player, remote ones included. The IL replaces the reads of ENT_Player.playerObject
/// in FindTarget with the chosen player (AimTransform, AimVelocity); the rest of the vanilla code runs as before.
/// </summary>
[HarmonyPatch(typeof(Barnacle_Tongue_Basic), nameof(Barnacle_Tongue_Basic.FindTarget))]
public static class Patch_DenizenVisual_FindTarget {
	private static void Prefix(Barnacle_Tongue_Basic __instance) => DenizenVisualSync.BeginFindTarget(__instance);

	private static Exception Finalizer(Exception __exception) {
		DenizenVisualSync.EndFindTarget();
		return __exception;
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		var playerObject = AccessTools.Field(typeof(ENT_Player), nameof(ENT_Player.playerObject));
		var cCon = AccessTools.Field(typeof(ENT_Player), nameof(ENT_Player.cCon));
		var getTransform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
		var getVelocity = AccessTools.PropertyGetter(typeof(CharacterController), nameof(CharacterController.velocity));
		var aimTransform = AccessTools.Method(typeof(DenizenVisualSync), nameof(DenizenVisualSync.AimTransform));
		var aimVelocity = AccessTools.Method(typeof(DenizenVisualSync), nameof(DenizenVisualSync.AimVelocity));

		var codes = new List<CodeInstruction>(instructions);
		var result = new List<CodeInstruction>(codes.Count);
		int transforms = 0, velocities = 0;
		for (int i = 0; i < codes.Count; i++) {
			var code = codes[i];
			if (!code.LoadsField(playerObject)) {
				result.Add(code);
				continue;
			}
			// playerObject.cCon.velocity → AimVelocity()
			if (i + 2 < codes.Count && codes[i + 1].LoadsField(cCon) && codes[i + 2].Calls(getVelocity)) {
				result.Add(Replace(code, aimVelocity));
				velocities++;
				i += 2;
				continue;
			}
			// playerObject.transform → AimTransform()
			if (i + 1 < codes.Count && codes[i + 1].Calls(getTransform)) {
				result.Add(Replace(code, aimTransform));
				transforms++;
				i += 1;
				continue;
			}
			// playerObject != null → AimTransform() != null
			if (i + 1 < codes.Count && codes[i + 1].opcode == OpCodes.Ldnull) {
				result.Add(Replace(code, aimTransform));
				continue;
			}
			// an unknown use: keep the vanilla FindTarget (it aims at the local player only)
			MPMain.LogWarning($"[MP Barnacle] FindTarget IL changed (unknown use of playerObject at {i}), aiming at remote players disabled");
			return codes;
		}
		if (transforms == 0 || velocities == 0) {
			MPMain.LogWarning($"[MP Barnacle] FindTarget IL changed (transform {transforms}, velocity {velocities}), aiming at remote players disabled");
			return codes;
		}
		return result;
	}

	/// <summary>Turns the instruction into a call in place, so the jump targets that point at it stay valid.</summary>
	private static CodeInstruction Replace(CodeInstruction code, MethodInfo method) {
		code.opcode = OpCodes.Call;
		code.operand = method;
		return code;
	}
}

/// <summary>A remote barnacle bites only the player that its tongue holds on this machine.</summary>
[HarmonyPatch(typeof(DEN_Barnacle), nameof(DEN_Barnacle.HurtHeld))]
public static class Patch_DenizenVisual_BarnacleHurt {
	private static bool Prefix(DEN_Barnacle __instance) => !DenizenVisualSync.IsRemote(__instance) || DenizenVisualSync.Instance.HoldsLocal(__instance);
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
