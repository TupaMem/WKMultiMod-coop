using System;
using System.Collections.Generic;
using UnityEngine;

namespace WKMPMod.Util;

/// <summary>
/// Mesh-only copies of a prefab (no scripts run): used for the ghost drones in the world and for the model previews in
/// the options. Ported from the item previews of WKConsole++ (same author).
/// </summary>
internal static class ModelCopy {
	/// <summary>A rotor of a copy: it spins about <see cref="Axis"/> (local to the copy's root).</summary>
	internal sealed class Rotor {
		public Transform Pivot = null!;
		public Quaternion Base;
		public Vector3 Axis;
	}

	// effect meshes (laser sights are ~47 m beams in the asset) would stretch the framing far beyond the model
	private static bool IsEffect(Transform t) => t.name.StartsWith("FX_") || t.name.Contains("Lasersight");

	private static bool IsRotor(string name) {
		string n = name.ToLowerInvariant();
		return n.Contains("rotor") || n.Contains("fan") || n.Contains("propel") || n.Contains("blade") || n.EndsWith("_prop")
			|| n.Contains("spin");
	}

	private static bool ActiveChain(Transform t, Transform root) {
		for (; t != null; t = t.parent) {
			if (!t.gameObject.activeSelf) return false;
			if (t == root) break;
		}
		return true;
	}

	/// <summary>
	/// Copies the prefab's visible meshes under <paramref name="parent"/>, in the prefab root's space. Materials come
	/// from <paramref name="material"/> (one per source material). Returns the rotors found (fans, propellers).
	/// </summary>
	public static List<Rotor> Build(GameObject prefab, Transform parent, Func<Material, Material> material, List<Mesh> tempMeshes) {
		var rotors = new List<Rotor>();
		var root = prefab.transform;
		Matrix4x4 toRoot = root.worldToLocalMatrix;

		void Add(Transform source, Mesh mesh, Material[] materials) {
			var m = toRoot * source.localToWorldMatrix;
			var g = new GameObject(source.name);
			g.transform.SetParent(parent, false);
			g.transform.localPosition = m.GetColumn(3);
			g.transform.localRotation = m.rotation;
			g.transform.localScale = m.lossyScale;
			g.AddComponent<MeshFilter>().sharedMesh = mesh;
			var copied = new Material[materials.Length];
			for (int i = 0; i < materials.Length; i++) copied[i] = material(materials[i]);
			var renderer = g.AddComponent<MeshRenderer>();
			renderer.sharedMaterials = copied;
			renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
			if (!IsRotor(source.name) && !IsRotor(source.parent != null ? source.parent.name : "")) return;

			// a rotor turns about its thinnest axis (the disc's normal), through the centre of its mesh
			var b = mesh.bounds;
			Vector3 e = b.extents;
			Vector3 localAxis = e.x <= e.y && e.x <= e.z ? Vector3.right : e.y <= e.z ? Vector3.up : Vector3.forward;
			var pivot = new GameObject(source.name + " Pivot").transform;
			pivot.SetParent(parent, false);
			pivot.localPosition = g.transform.localPosition + g.transform.localRotation * Vector3.Scale(g.transform.localScale, b.center);
			pivot.localRotation = Quaternion.identity;
			g.transform.SetParent(pivot, true);
			rotors.Add(new Rotor {
				Pivot = pivot,
				Base = pivot.localRotation,
				Axis = (g.transform.localRotation * localAxis).normalized,
			});
		}

		foreach (var mf in prefab.GetComponentsInChildren<MeshFilter>(true)) {
			var mr = mf.GetComponent<MeshRenderer>();
			if (mr == null || mf.sharedMesh == null || !mr.enabled || IsEffect(mf.transform) || !ActiveChain(mf.transform, root)) continue;
			Add(mf.transform, mf.sharedMesh, mr.sharedMaterials);
		}
		foreach (var sk in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true)) {
			if (sk.sharedMesh == null || !sk.enabled || IsEffect(sk.transform) || !ActiveChain(sk.transform, root)) continue;
			// the pose the game shows (bones included); the bind-pose mesh alone is misplaced for many denizens
			var baked = new Mesh();
			try { sk.BakeMesh(baked); } catch (Exception) { baked = null; }
			if (baked != null) tempMeshes.Add(baked);
			Add(sk.transform, baked != null && baked.vertexCount > 0 ? baked : sk.sharedMesh, sk.sharedMaterials);
		}
		return rotors;
	}

	/// <summary>Turns the rotors by <paramref name="angle"/> degrees from their rest pose.</summary>
	public static void Spin(List<Rotor> rotors, float angle) {
		foreach (var r in rotors) {
			if (r.Pivot != null) r.Pivot.localRotation = Quaternion.AngleAxis(angle, r.Axis) * r.Base;
		}
	}

	#region[Preview]

	private static readonly Dictionary<string, RenderTexture> _previews = new();
	private static Camera? _cam;
	private static Transform? _rig;
	private static Light? _sun;
	private static Shader? _litShader;
	private static readonly Vector3 FAR = new Vector3(30000f, 30000f, 30000f);
	private static readonly Vector3 CAM_DIR = new Vector3(0.7f, 0.5f, -1f).normalized;

	private static void EnsureRig() {
		if (_cam != null) return;
		var holder = new GameObject("MP Preview Rig");
		UnityEngine.Object.DontDestroyOnLoad(holder);
		holder.transform.position = FAR;
		_rig = holder.transform;
		var camGo = new GameObject("MP Preview Camera");
		UnityEngine.Object.DontDestroyOnLoad(camGo);
		_cam = camGo.AddComponent<Camera>();
		_cam.enabled = false;
		_cam.clearFlags = CameraClearFlags.SolidColor;
		_cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
		_cam.fieldOfView = 30f;
		_cam.allowHDR = false;
		_cam.allowMSAA = false;
		_cam.useOcclusionCulling = false;
		// our own light, on only while we render, so the game's lighting is never changed
		var sunGo = new GameObject("MP Preview Sun");
		UnityEngine.Object.DontDestroyOnLoad(sunGo);
		_sun = sunGo.AddComponent<Light>();
		_sun.type = LightType.Directional;
		_sun.intensity = 1.2f;
		_sun.shadows = LightShadows.None;
		_sun.enabled = false;
	}

	/// <summary>
	/// A 128x128 point-filtered picture of the prefab (cached by name), or null. The game's materials are Bakery-lit and
	/// render black without baked light maps, so the picture uses plain lit copies under its own light.
	/// </summary>
	public static RenderTexture? Preview(GameObject prefab) {
		if (prefab == null) return null;
		if (_previews.TryGetValue(prefab.name, out var cached) && cached != null) return cached;
		GameObject? clone = null;
		var temps = new List<Material>();
		var tempMeshes = new List<Mesh>();
		try {
			EnsureRig();
			_litShader ??= Shader.Find("Standard") ?? Shader.Find("Legacy Shaders/Diffuse") ?? Shader.Find("Sprites/Default");
			clone = new GameObject("p");
			clone.transform.SetParent(_rig, false);
			Build(prefab, clone.transform, source => {
				if (_litShader == null) return source;
				var c = new Material(_litShader);
				temps.Add(c);
				if (source != null) {
					if (source.HasProperty("_MainTex")) c.mainTexture = source.mainTexture;
					if (source.HasProperty("_Color")) c.color = source.color;
				}
				return c;
			}, tempMeshes);
			var renderers = clone.GetComponentsInChildren<Renderer>();
			if (renderers.Length == 0) return null;
			// the front (+Z) a little to the left of the camera: a face turned straight at it looks flat
			clone.transform.rotation = Quaternion.AngleAxis(
				Vector3.SignedAngle(Vector3.forward, Quaternion.AngleAxis(25f, Vector3.up) * Vector3.ProjectOnPlane(CAM_DIR, Vector3.up), Vector3.up),
				Vector3.up);
			Bounds b = renderers[0].bounds;
			foreach (var r in renderers) b.Encapsulate(r.bounds);
			float radius = Mathf.Max(b.extents.magnitude, 0.001f);
			float dist = radius / Mathf.Sin(_cam!.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.05f;
			_cam.transform.position = b.center + CAM_DIR * dist;
			_cam.transform.LookAt(b.center);
			_cam.nearClipPlane = Mathf.Max(0.01f, dist - radius * 1.5f);
			_cam.farClipPlane = dist + radius * 2f;
			var rt = new RenderTexture(128, 128, 16, RenderTextureFormat.ARGB32) { filterMode = FilterMode.Point };
			_cam.targetTexture = rt;
			_sun!.transform.rotation = Quaternion.LookRotation(-CAM_DIR);
			_sun.enabled = true;
			_cam.Render();
			_sun.enabled = false;
			_cam.targetTexture = null;
			_previews[prefab.name] = rt;
			return rt;
		} catch (Exception ex) {
			WKMPMod.Core.MPMain.LogWarning($"[Preview] {prefab.name}: {ex.Message}");
			return null;
		} finally {
			if (clone != null) UnityEngine.Object.DestroyImmediate(clone);
			foreach (var t in temps) UnityEngine.Object.DestroyImmediate(t);
			foreach (var m in tempMeshes) UnityEngine.Object.DestroyImmediate(m);
		}
	}

	#endregion
}
