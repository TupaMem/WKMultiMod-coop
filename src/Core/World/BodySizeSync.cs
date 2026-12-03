using Steamworks.Data;
using System;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// The local player's body (the character controller: height, radius and where its centre sits) is sent when it changes,
/// e.g. on crouch, and once a second otherwise. Remote copies take it at once, so the capsules every other machine
/// tests against (shots, grabs, triggers, the physics of the copy) match the body the owner really has. Before this
/// the copies took the size every ten seconds and never knew about crouching.
/// </summary>
public class BodySizeSync : Singleton<BodySizeSync>, ISyncModule {
	public const byte KIND_BODY_SIZE = 34; // float height, float radius, float centre y (world units)

	private const float REPEAT_INTERVAL = 1f;
	private const float CHANGE_INTERVAL = 0.05f; // while crouching the size changes every frame; at most this often
	private const float CHANGE_EPSILON = 0.005f;

	private float _height = -1f, _radius = -1f, _centerY = 0f;
	private float _lastSent = -999f;

	public string ModuleName => "BodySizeSync";
	public bool IsEnabled { get; set; } = true;

	private BodySizeSync() { }

	public void OnResetMap() { _height = -1f; _radius = -1f; }
	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	public void SyncUpdate(float deltaTime) {
		if (!MPCore.CanSync) return;
		var player = ENT_Player.GetPlayer();
		if (player == null || player.cCon == null) return;
		var scale = player.transform.localScale;
		float height = scale.y * player.cCon.height;
		float radius = Mathf.Sqrt(scale.x * scale.z) * player.cCon.radius;
		float centerY = scale.y * player.cCon.center.y;
		bool changed = Mathf.Abs(height - _height) > CHANGE_EPSILON || Mathf.Abs(radius - _radius) > CHANGE_EPSILON
			|| Mathf.Abs(centerY - _centerY) > CHANGE_EPSILON;
		float now = Time.unscaledTime;
		bool due = (changed && now - _lastSent >= CHANGE_INTERVAL) || now - _lastSent >= REPEAT_INTERVAL;
		if (!due) return;
		_height = height;
		_radius = radius;
		_centerY = centerY;
		_lastSent = now;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_BODY_SIZE);
		writer.Put(height);
		writer.Put(radius);
		writer.Put(centerY);
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	public void HandlePacket(IDType senderId, DataReader reader) {
		try {
			float height = reader.GetFloat();
			float radius = reader.GetFloat();
			float centerY = reader.GetFloat();
			if (RPManager.Instance.Players.TryGetValue(senderId, out var container) && container != null)
				container.ApplyBodySize(height, radius, centerY);
		} catch (Exception ex) {
			MPMain.LogError($"[BodySizeSync] packet: {ex}");
		}
	}
}
