using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Plain props (CL_Prop: crates, chairs, radios). Each prop has one owner that simulates it; everyone else holds the
/// body kinematic and follows the owner\x27s pose.
/// <para>
/// Owner: the host by default; the player who grabs a prop claims it, and so does a player who walks into a prop whose
/// owner has been quiet for a second. The owner sends its pose at 10 Hz while the body is awake, plus one final pose
/// when it sleeps. Props that are kinematic in the vanilla game (stuck, fixed) are left as they are.
/// </para>
/// </summary>
public class PropSync : Singleton<PropSync>, ISyncModule {
	public const byte KIND_POSE = 19;  // owner -> everyone: ulong key, Vector3 pos, quaternion (x, y, z, w)
	public const byte KIND_CLAIM = 20; // player -> everyone: ulong key, the sender owns this prop now

	private const float SEND_INTERVAL = 0.1f;
	private const float OWNER_QUIET = 1f;      // seconds without a pose before another nearby player may claim
	private const float CLAIM_RADIUS = 1.2f;   // metres from the local player
	private const float PLAYER_MOVING = 0.5f;  // m/s: a walking player pushes props, a standing one does not
	private const float FOLLOW_RATE = 12f;

	private sealed class Entry {
		public CL_Prop Prop = null!;
		public Rigidbody Rb = null!;
		public IDType Owner;
		public float LastPoseTime = -999f;
		public bool WasAwake = true;
		public bool Forced;            // this module made the body kinematic (it was dynamic before)
		public bool HasTarget;
		public Vector3 TargetPos;
		public Quaternion TargetRot;
	}

	private readonly Dictionary<ulong, Entry> _props = new();
	private readonly TickTimer _sendTick = new TickTimer(SEND_INTERVAL, true, staggered: true);
	private readonly List<ulong> _dead = new();
	private Vector3 _lastPlayerPos;
	private bool _havePlayerPos;
	private float _playerSpeed;
	private Vector3 _playerPos;

	public string ModuleName => "PropSync";
	public bool IsEnabled { get; set; } = true;

	private PropSync() { }

	public void OnResetMap() => _props.Clear();
	public void OnLeave() => _props.Clear();
	public void OnEnd() => _props.Clear();

	internal static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));

	/// <summary>Called when a prop starts in a lobby run (Patch_PropSync_Start).</summary>
	internal void Register(CL_Prop prop) {
		if (prop == null || prop is RemoteProp || !MPCore.IsInLobby || !MPCore.CanSync) return;
		if (prop.GetComponentInParent<Item_Object>(true) != null || prop.GetComponentInParent<ENT_Player>(true) != null) return;
		var rb = prop.GetRigidbody();
		if (rb == null) return;
		ulong key = KeyOf(prop);
		if (key == 0 || _props.ContainsKey(key)) return;
		var entry = new Entry { Prop = prop, Rb = rb, Owner = MPSteamworks.Instance.HostSteamId };
		_props[key] = entry;
		Apply(entry);
		if (prop.hideOnKill) prop.onKill.AddListener(() => BreakSync.Send(prop));
	}

	/// <summary>The hideable prop with this key, for a remote break (BreakSync).</summary>
	internal GameObject BreakableObjectOf(ulong key) =>
		_props.TryGetValue(key, out var e) && e.Prop != null ? e.Prop.gameObject : null;

	/// <summary>Local player grabbed a prop (Patch_PropSync_Interact).</summary>
	internal void OnLocalInteract(CL_Prop prop) {
		if (!_props.TryGetValue(KeyOf(prop), out var entry) || entry.Owner == MPSteamworks.UserSteamId) return;
		Claim(KeyOf(prop), entry, "grab");
	}

	public void SyncUpdate(float deltaTime) {
		if (_props.Count == 0) return;
		UpdatePlayer(deltaTime);
		var me = MPSteamworks.UserSteamId;
		bool sendNow = _sendTick.TryTick();
		float now = Time.unscaledTime;
		_dead.Clear();
		foreach (var kv in _props) {
			var e = kv.Value;
			if (e.Prop == null || e.Rb == null) { _dead.Add(kv.Key); continue; }
			if (e.Owner == me) {
				bool asleep = e.Rb.IsSleeping();
				if (sendNow && (!asleep || e.WasAwake)) SendPose(kv.Key, e);
				e.WasAwake = !asleep;
				continue;
			}
			if (e.HasTarget) {
				float k = 1f - Mathf.Exp(-FOLLOW_RATE * deltaTime);
				var t = e.Prop.transform;
				t.position = Vector3.Lerp(t.position, e.TargetPos, k);
				t.rotation = Quaternion.Slerp(t.rotation, e.TargetRot, k);
			}
			if (_playerSpeed > PLAYER_MOVING && now - e.LastPoseTime > OWNER_QUIET
				&& Vector3.Distance(e.Prop.transform.position, _playerPos) < CLAIM_RADIUS) {
				Claim(kv.Key, e, "touch");
			}
		}
		foreach (var key in _dead) _props.Remove(key);
	}

	private void UpdatePlayer(float deltaTime) {
		var player = ENT_Player.GetPlayer();
		if (player == null) { _havePlayerPos = false; _playerSpeed = 0f; return; }
		_playerPos = player.transform.position;
		if (_havePlayerPos && deltaTime > 0f) _playerSpeed = Vector3.Distance(_playerPos, _lastPlayerPos) / deltaTime;
		_lastPlayerPos = _playerPos;
		_havePlayerPos = true;
	}

	/// <summary>Owner: dynamic as in vanilla. Non-owner: kinematic, unless vanilla already had it kinematic.</summary>
	private static void Apply(Entry e) {
		bool owned = e.Owner == MPSteamworks.UserSteamId;
		if (owned) {
			if (e.Forced) { e.Rb.isKinematic = false; e.Forced = false; }
		} else if (!e.Rb.isKinematic) {
			e.Rb.isKinematic = true;
			e.Forced = true;
		}
	}

	private void Claim(ulong key, Entry e, string why) {
		e.Owner = MPSteamworks.UserSteamId;
		e.WasAwake = true;
		Apply(e);
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_CLAIM);
		writer.Put(key);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		MPMain.LogInfo($"[PropSync] claim {e.Prop.name} ({why})");
	}

	private static void SendPose(ulong key, Entry e) {
		var t = e.Prop.transform;
		var q = t.rotation;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_POSE);
		writer.Put(key);
		writer.Put(t.position);
		writer.Put(q.x);
		writer.Put(q.y);
		writer.Put(q.z);
		writer.Put(q.w);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			ulong key = reader.GetULong();
			if (!_props.TryGetValue(key, out var e) || e.Prop == null) return;
			if (kind == KIND_CLAIM) {
				if (e.Owner == senderId) return;
				e.Owner = senderId;
				e.LastPoseTime = Time.unscaledTime;
				Apply(e);
				MPMain.LogInfo($"[PropSync] {e.Prop.name} owner -> {senderId}");
				return;
			}
			if (kind != KIND_POSE || e.Owner != senderId) return;
			e.TargetPos = reader.GetVector3();
			e.TargetRot = new Quaternion(reader.GetFloat(), reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
			e.HasTarget = true;
			e.LastPoseTime = Time.unscaledTime;
		} catch (Exception ex) {
			MPMain.LogError($"[PropSync] packet {kind}: {ex}");
		}
	}
}

[HarmonyPatch(typeof(CL_Prop), "Start")]
public static class Patch_PropSync_Start {
	private static void Postfix(CL_Prop __instance) {
		try {
			PropSync.Instance.Register(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[PropSync] register: {ex}");
		}
	}
}

[HarmonyPatch(typeof(CL_Prop), nameof(CL_Prop.Interact))]
public static class Patch_PropSync_Interact {
	private static void Postfix(CL_Prop __instance) {
		try {
			PropSync.Instance.OnLocalInteract(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[PropSync] interact: {ex}");
		}
	}
}
