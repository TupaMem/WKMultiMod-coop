using HarmonyLib;
﻿using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.NetWork;
using WKMPMod.RemotePlayers;

namespace WKMPMod.World;

/// <summary>
/// Free camera for a dead co-op player. It follows a living teammate and lets the ghost look around and switch
/// targets with Jump / Crouch. While the local player is dead the game does not drive the camera, so writing
/// <see cref="ENT_Player.camRoot"/> directly is enough.
/// </summary>
public class GhostCamera : MonoBehaviour {
	private static GhostCamera? _instance;

	private ENT_Player? _local;
	private float _eye = 1.6f;
	private float _yaw;
	private float _pitch;
	private IDType _lastTarget;
	private Vector3 _pivot;
	// the camera root pose before the ghost took it over; restored on revive
	private Vector3 _savedLocalPos;
	private Quaternion _savedLocalRot;
	private Vector3 _savedCamPos;
	private Quaternion _savedCamRot;
	private Vector3 _savedCamTransformPos;
	private Quaternion _savedCamTransformRot;
	private bool _saved;
	private float _bodyMoveTime;
	private const float BODY_FOLLOW_DISTANCE = 12f;

	private readonly List<IDType> _targets = new();
	private int _index;
	private float _retargetTime;
	private float _switchCooldown;

	public static void Begin(ENT_Player local) {
		try {
			Stop();
			if (local == null) return;
			var go = new GameObject("MP Ghost Camera");
			_instance = go.AddComponent<GhostCamera>();
			_instance._local = local;
			if (local.camRoot != null) {
				_instance._savedLocalPos = local.camRoot.transform.localPosition;
				_instance._savedLocalRot = local.camRoot.transform.localRotation;
				if (local.cam != null) {
					_instance._savedCamPos = local.cam.transform.localPosition;
					_instance._savedCamRot = local.cam.transform.localRotation;
				}
				if (local.camTransform != null) {
					_instance._savedCamTransformPos = local.camTransform.localPosition;
					_instance._savedCamTransformRot = local.camTransform.localRotation;
				}
				_instance._saved = true;
			}

			float eye = local.mainCamTarget != null ? local.mainCamTarget.localPosition.y : 1.6f;
			_instance._eye = Mathf.Clamp(eye > 0.05f ? eye : 1.6f, 0.2f, 3f);

			// start from where the camera actually looks; the death view may roll it, so read the world rotation
			var look = local.cam != null ? local.cam.transform.eulerAngles
				: local.camRoot != null ? local.camRoot.transform.eulerAngles : local.transform.eulerAngles;
			_instance._yaw = look.y;
			float pitch = look.x;
			if (pitch > 180f) pitch -= 360f;
			_instance._pitch = Mathf.Clamp(pitch, -80f, 80f);
			_instance._retargetTime = 0f;
			MPMain.LogInfo("[GhostSync] ghost camera started");
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] ghost camera begin: {ex}");
			Stop();
		}
	}

	public static void Stop() {
		try {
			if (_instance == null) return;
			// give the camera back to the player exactly as it was before death, or the controls point elsewhere
			var local = _instance._local;
			if (_instance._saved && local != null && local.camRoot != null) {
				local.camRoot.transform.localPosition = _instance._savedLocalPos;
				local.camRoot.transform.localRotation = _instance._savedLocalRot;
				if (local.cam != null) {
					local.cam.transform.localPosition = _instance._savedCamPos;
					local.cam.transform.localRotation = _instance._savedCamRot;
				}
				if (local.camTransform != null) {
					local.camTransform.localPosition = _instance._savedCamTransformPos;
					local.camTransform.localRotation = _instance._savedCamTransformRot;
				}
			}
			UnityEngine.Object.Destroy(_instance.gameObject);
		} catch {
			// ignore
		} finally {
			_instance = null;
		}
	}

	private void Update() {
		try {
			if (_local == null || !_local.IsDead()) {
				Stop();
				return;
			}

			if (Time.unscaledTime >= _retargetTime) {
				RefreshTargets();
				_retargetTime = Time.unscaledTime + 0.5f;
			}

			if (_switchCooldown > 0f) _switchCooldown -= Time.unscaledDeltaTime;
			if (_targets.Count > 1 && _switchCooldown <= 0f) {
				if (InputManager.GetButton("Jump").Down) {
					_index = (_index + 1) % _targets.Count;
					_switchCooldown = 0.25f;
				} else if (InputManager.GetButton("Crouch").Down) {
					_index = (_index - 1 + _targets.Count) % _targets.Count;
					_switchCooldown = 0.25f;
				}
			}

			Vector2 look = InputManager.GetLookVector();
			_yaw += look.x;
			float dy = look.y;
			if (SettingsManager.settings.invertY) dy = -dy;
			_pitch = Mathf.Clamp(_pitch - dy, -80f, 80f);
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] ghost camera update: {ex}");
		}
	}

	private const float ORBIT_DISTANCE = 3.5f;
	private const float ORBIT_RADIUS = 0.25f;

	/// <summary>
	/// Orbit camera: the ghost looks at the watched player from behind and around it (mouse turns the orbit), and the
	/// camera is pulled in front of walls so it never looks through the level.
	/// </summary>
	private void LateUpdate() {
		try {
			var local = _local;
			if (local == null || local.camRoot == null) return;
			var rotation = Quaternion.Euler(_pitch, _yaw, 0f);
			var container = CurrentTarget(out IDType target);
			if (container == null || container.PlayerObject == null) {
				local.camRoot.transform.rotation = rotation;
				return;
			}
			Vector3 pivot = container.PlayerObject.transform.position + Vector3.up * _eye;
			if (target != _lastTarget) {
				_pivot = pivot;
				_lastTarget = target;
			} else {
				float k = 1f - Mathf.Exp(-12f * Time.unscaledDeltaTime);
				_pivot = Vector3.Distance(_pivot, pivot) > 20f ? pivot : Vector3.Lerp(_pivot, pivot, k);
			}
			Vector3 back = rotation * Vector3.back;
			float distance = ORBIT_DISTANCE;
			foreach (var hit in Physics.SphereCastAll(_pivot, ORBIT_RADIUS, back, ORBIT_DISTANCE,
				Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) {
				if (hit.collider == null) continue;
				// players (remote models, the local dead body) are not walls
				if (hit.collider.GetComponentInParent<WKMPMod.Components.RemotePlayer>() != null) continue;
				if (hit.collider.GetComponentInParent<ENT_Player>() != null) continue;
				if (hit.distance < distance) distance = hit.distance;
			}
			Vector3 camPos = _pivot + back * Mathf.Max(0f, distance - 0.05f);
			local.camRoot.transform.SetPositionAndRotation(camPos, rotation);
			// drive the camera itself in world space: the camera children keep the dead view's tilt/roll
			if (local.camTransform != null) local.camTransform.SetPositionAndRotation(camPos, rotation);
			if (local.cam != null) local.cam.transform.SetPositionAndRotation(camPos, rotation);

			// the world streams levels around the local player: carry the (dead, collider-less) body along with the
			// watched player so the ghost sees loaded tiles there
			if (Time.unscaledTime >= _bodyMoveTime) {
				_bodyMoveTime = Time.unscaledTime + 0.5f;
				Vector3 body = container.PlayerObject.transform.position;
				if (Vector3.Distance(local.transform.position, body) > BODY_FOLLOW_DISTANCE) local.transform.position = body;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] ghost camera late update: {ex}");
		}
	}

	private RPContainer? CurrentTarget(out IDType id) {
		id = 0;
		if (_targets.Count == 0) return null;
		if (_index >= _targets.Count) _index = 0;
		id = _targets[_index];
		if (!RPManager.Instance.Players.TryGetValue(id, out var container)) return null;
		if (container == null || !container.IsModelReady || container.IsDead || container.PlayerObject == null) return null;
		return container;
	}

	private void RefreshTargets() {
		try {
			_targets.Clear();
			bool separate = GhostSync.LocalGhostSeparate;
			var any = new List<IDType>();
			foreach (var kvp in RPManager.Instance.Players) {
				var container = kvp.Value;
				if (container == null || !container.IsModelReady || container.IsDead || container.PlayerObject == null) continue;
				if (MassSync.Instance.IsChamber(kvp.Key)) continue;
				if (GhostSync.IsOutOfRun(kvp.Key)) continue;
				any.Add(kvp.Key);
				// shortcut players live in a different coordinate frame: only same-branch ghosts follow them
				if (separate == MassSync.Instance.IsSeparate(kvp.Key)) _targets.Add(kvp.Key);
			}
			// a shortcut ghost with nobody left there reloads onto the main route (GhostSync.UpdateEmptyShortcut)
			if (_targets.Count == 0) _targets.AddRange(any);

			_targets.Sort();
			if (_index >= _targets.Count) _index = 0;
			if (_targets.Count > 0 && !_targets.Contains(_lastTarget)) _lastTarget = 0;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] ghost targets: {ex}");
		}
	}
}

/// <summary>Diagnostics: who starts and ends a computer camera takeover, and in what state the local player is.</summary>
[HarmonyPatch(typeof(UT_CameraTakeover), nameof(UT_CameraTakeover.TakeoverCamera))]
public static class Patch_CameraTakeover_Begin {
	private static void Postfix(UT_CameraTakeover __instance) {
		try {
			MPMain.LogInfo($"[CameraTakeover] begin on {__instance.transform.root.name}/{__instance.name} {GhostSync.HandsState(ENT_Player.GetPlayer())} ghost={GhostSync.IsGhost(MPSteamworks.UserSteamId)}");
		} catch (Exception ex) {
			MPMain.LogError($"[CameraTakeover] begin log: {ex.Message}");
		}
	}
}

[HarmonyPatch(typeof(UT_CameraTakeover), nameof(UT_CameraTakeover.EndTakeover))]
public static class Patch_CameraTakeover_End {
	private static void Postfix(UT_CameraTakeover __instance) {
		try {
			MPMain.LogInfo($"[CameraTakeover] end on {__instance.transform.root.name}/{__instance.name} ghost={GhostSync.IsGhost(MPSteamworks.UserSteamId)}");
		} catch (Exception ex) {
			MPMain.LogError($"[CameraTakeover] end log: {ex.Message}");
		}
	}
}
