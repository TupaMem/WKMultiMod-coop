using System;
using System.Collections.Generic;
using UnityEngine;

namespace WKMPMod.Util;

/// <summary>
/// Scene objects of one type, by their sync key. A scene search costs milliseconds, so a packet handler must not run one
/// per packet: a timer state arrives several times a second. The index is searched again only when a key is missing or its
/// object was destroyed, and at most once per <see cref="MIN_REBUILD_INTERVAL"/> seconds, so a burst of packets for objects
/// that are not in this scene costs one search. An object that appears less than that interval before its packet is missed.
/// </summary>
internal sealed class SyncIndex<T> where T : UnityEngine.Object {
	private const float MIN_REBUILD_INTERVAL = 0.5f;

	private readonly Func<T, ulong> _keyOf;
	private readonly Dictionary<ulong, T> _byKey = new();
	private float _lastRebuild = float.NegativeInfinity;

	public SyncIndex(Func<T, ulong> keyOf) => _keyOf = keyOf;

	/// <summary>Finds the object with this key, or returns false when there is none.</summary>
	public bool TryGet(ulong key, out T found) {
		if (Lookup(key, out found)) return true;
		if (Time.unscaledTime - _lastRebuild < MIN_REBUILD_INTERVAL) return false;
		_lastRebuild = Time.unscaledTime;
		_byKey.Clear();
		foreach (var obj in UnityEngine.Object.FindObjectsOfType<T>(true)) {
			ulong objKey = _keyOf(obj);
			if (!_byKey.ContainsKey(objKey)) _byKey.Add(objKey, obj);
		}
		return Lookup(key, out found);
	}

	private bool Lookup(ulong key, out T found) {
		found = default;
		if (!_byKey.TryGetValue(key, out var candidate)) return false;
		UnityEngine.Object alive = candidate; // Unity's null test: a destroyed object reads as null
		if (alive == null) return false;
		found = candidate;
		return true;
	}
}
