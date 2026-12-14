using Steamworks.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Ghosts are seen by the other players as small drones. A ghost sends where its camera is; every other machine draws
/// the drone that ghost picked in its options (a mesh-only copy of one of the game's drones, 40% of its size, unlit so
/// it reads in the dark) with its rotors spinning. The drone goes when the ghost is revived, leaves or stops sending.
/// </summary>
public class GhostDroneSync : Singleton<GhostDroneSync>, ISyncModule {
	public const byte KIND_GHOST_POSE = 40; // ghost -> everyone: Vector3 camera position, float yaw

	/// <summary>Member data: the prefab name of this player's ghost drone.</summary>
	public const string MEMBER_DRONE = "ghost drone";
	public const string DEFAULT_DRONE = "Denizen_Drone";
	// the game's drones; the ones this build does not have are left out
	private static readonly string[] CANDIDATES = {
		"Denizen_Drone", "Denizen_Drone_Gun", "Denizen_Drone_Core", "Denizen_Drone_Heavy", "Denizen_Drone_Buddy",
	};

	private const float SCALE = 0.4f;          // 60% smaller than the drone
	private const float SEND_INTERVAL = 0.1f;
	private const float STALE = 3f;            // no pose for this long: the drone is hidden
	private const float FOLLOW = 12f;          // position smoothing between poses
	private const float ROTOR_SPEED = 1440f;   // degrees per second

	private sealed class Drone {
		public GameObject Root = null!;
		public string Model = "";
		public List<ModelCopy.Rotor> Rotors = new();
		public List<Mesh> Meshes = new();
		public List<Material> Materials = new();
		public Vector3 Target;
		public float Yaw;
		public float LastPose = -999f;
		public float Angle;
	}

	private readonly Dictionary<IDType, Drone> _drones = new();
	private readonly Dictionary<IDType, (Vector3 pos, float yaw, float time)> _poses = new();
	private float _lastSent = -999f;
	private float _lastPublish = -999f;
	private static List<string>? _available;
	private static Shader? _unlit;

	public string ModuleName => "GhostDroneSync";
	public bool IsEnabled { get; set; } = true;

	private GhostDroneSync() { }

	public void OnResetMap() {
		foreach (var id in _drones.Keys.ToList()) Remove(id);
		_poses.Clear();
	}
	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	/// <summary>The drone models this game build has, in a fixed order.</summary>
	public static List<string> AvailableModels() {
		if (_available != null && _available.Count > 0) return _available;
		var list = new List<string>();
		foreach (var name in CANDIDATES) {
			try {
				if (CL_AssetManager.GetAssetGameObject(name) != null) list.Add(name);
			} catch {
				// the asset database is not loaded yet
			}
		}
		if (list.Count > 0) _available = list;
		return list;
	}

	/// <summary>A readable name: Denizen_Drone_Heavy -> HEAVY, Denizen_Drone -> DRONE.</summary>
	public static string DisplayName(string model) {
		string rest = model.StartsWith("Denizen_Drone_") ? model.Substring("Denizen_Drone_".Length) : "Drone";
		return rest.Replace('_', ' ').ToUpperInvariant();
	}

	public static GameObject? Prefab(string model) {
		try {
			return CL_AssetManager.GetAssetGameObject(model);
		} catch {
			return null;
		}
	}

	public void SyncUpdate(float deltaTime) {
		float now = Time.unscaledTime;
		// our choice, published for the others (the options pane also publishes it at once)
		if (now - _lastPublish > 2f) {
			_lastPublish = now;
			try {
				if (MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MEMBER_DRONE) != MPConfig.GhostDrone)
					MPSteamworks.Instance.SetMemberData(MEMBER_DRONE, MPConfig.GhostDrone);
			} catch {
				// not in a lobby
			}
		}

		if (GhostSync.LocalIsGhost && now - _lastSent >= SEND_INTERVAL) {
			var cam = Camera.main;
			if (cam != null) {
				_lastSent = now;
				var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
				writer.Put(KIND_GHOST_POSE);
				writer.Put(cam.transform.position);
				writer.Put(cam.transform.eulerAngles.y);
				MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
			}
		}

		foreach (var (id, pose) in _poses.ToList()) {
			bool show = GhostSync.IsGhost(id) && now - pose.time < STALE && id != MPSteamworks.UserSteamId;
			if (!show) {
				Remove(id);
				if (!GhostSync.IsGhost(id)) _poses.Remove(id);
				continue;
			}
			string model = ModelOf(id);
			if (!_drones.TryGetValue(id, out var drone) || drone.Root == null || drone.Model != model) {
				Remove(id);
				drone = Create(model);
				if (drone == null) continue;
				drone.Root.transform.position = pose.pos;
				_drones[id] = drone;
			}
			drone.Target = pose.pos;
			drone.Yaw = pose.yaw;
			float k = 1f - Mathf.Exp(-FOLLOW * deltaTime);
			drone.Root.transform.position = Vector3.Lerp(drone.Root.transform.position, drone.Target, k);
			drone.Root.transform.rotation = Quaternion.Slerp(drone.Root.transform.rotation, Quaternion.Euler(0f, drone.Yaw, 0f), k);
			drone.Angle = (drone.Angle + ROTOR_SPEED * deltaTime) % 360f;
			ModelCopy.Spin(drone.Rotors, drone.Angle);
		}
	}

	public void HandlePacket(IDType senderId, DataReader reader) {
		try {
			var pos = reader.GetVector3();
			float yaw = reader.GetFloat();
			if (senderId == MPSteamworks.UserSteamId) return;
			_poses[senderId] = (pos, yaw, Time.unscaledTime);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostDrone] packet: {ex}");
		}
	}

	private static string ModelOf(IDType id) {
		try {
			string model = MPSteamworks.Instance.GetMemberData(id, MEMBER_DRONE);
			if (!string.IsNullOrEmpty(model) && AvailableModels().Contains(model)) return model;
		} catch {
			// fall back below
		}
		var available = AvailableModels();
		return available.Contains(DEFAULT_DRONE) || available.Count == 0 ? DEFAULT_DRONE : available[0];
	}

	private static Drone? Create(string model) {
		var prefab = Prefab(model);
		if (prefab == null) return null;
		var drone = new Drone { Model = model };
		try {
			drone.Root = new GameObject("MP Ghost Drone " + model);
			drone.Root.transform.localScale = Vector3.one * SCALE;
			// unlit copies: the game's Bakery-lit materials go black without baked light, and a ghost should read in the dark
			_unlit ??= Shader.Find("Unlit/Texture") ?? Shader.Find("Sprites/Default");
			drone.Rotors = ModelCopy.Build(prefab, drone.Root.transform, source => {
				if (_unlit == null || source == null) return source!;
				var m = new Material(_unlit);
				if (source.HasProperty("_MainTex")) m.mainTexture = source.mainTexture;
				if (m.HasProperty("_Color")) m.color = source.HasProperty("_Color") ? source.color : UnityEngine.Color.white;
				drone.Materials.Add(m);
				return m;
			}, drone.Meshes);
			MPMain.LogInfo($"[GhostDrone] {model}: {drone.Rotors.Count} rotors");
			return drone;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostDrone] create {model}: {ex}");
			Destroy(drone);
			return null;
		}
	}

	private void Remove(IDType id) {
		if (_drones.TryGetValue(id, out var drone)) Destroy(drone);
		_drones.Remove(id);
	}

	private static void Destroy(Drone drone) {
		if (drone.Root != null) UnityEngine.Object.Destroy(drone.Root);
		foreach (var m in drone.Materials) if (m != null) UnityEngine.Object.Destroy(m);
		foreach (var m in drone.Meshes) if (m != null) UnityEngine.Object.Destroy(m);
	}
}
