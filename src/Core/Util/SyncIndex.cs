using System;
using System.Collections.Generic;
using UnityEngine;

namespace WKMPMod.Util;

/// <summary>
/// Scene objects of one type, by sync key, for packet handlers. A scene search costs milliseconds, so it runs at most once
/// per <see cref="MIN_SCAN_INTERVAL"/> seconds, and only while a packet looks for an object the index does not have.
/// A packet whose object is not there yet (created after the last search, or its tile is not generated yet) waits in the
/// index: it is applied when <see cref="Pump"/> finds the object, and dropped after <see cref="WAIT"/> seconds. A newer
/// packet for the same key replaces the waiting one: packets carry absolute states, so the last one is what counts.
/// </summary>
internal sealed class SyncIndex<T> : ISyncIndex where T : UnityEngine.Object {
	private const float MIN_SCAN_INTERVAL = 0.5f;
	private const float WAIT = 5f;

	private sealed class Pending {
		public readonly Action<T> Apply;
		public readonly Action? Expired;
		public readonly float Until;

		public Pending(Action<T> apply, Action? expired, float until) {
			Apply = apply;
			Expired = expired;
			Until = until;
		}
	}

	private readonly Func<T, ulong> _keyOf;
	private readonly Dictionary<ulong, T> _byKey = new();
	private readonly Dictionary<ulong, Pending> _waiting = new();
	private readonly List<(ulong Key, Pending Packet, T Found)> _ready = new();
	private readonly List<(ulong Key, Pending Packet)> _gone = new();
	private float _lastScan = float.NegativeInfinity;

	public SyncIndex(Func<T, ulong> keyOf) {
		_keyOf = keyOf;
		SyncIndexes.Add(this);
	}

	/// <summary>
	/// Runs <paramref name="apply"/> on the object with this key now, or once it exists. <paramref name="expired"/> runs
	/// if the object does not appear within <see cref="WAIT"/> seconds.
	/// </summary>
	public void Apply(ulong key, Action<T> apply, Action? expired = null) {
		_waiting.Remove(key);
		bool here = Lookup(key, out var found) || (ScanIfDue() && Lookup(key, out found));
		if (here) {
			apply(found);
			return;
		}
		_waiting[key] = new Pending(apply, expired, Time.unscaledTime + WAIT);
	}

	/// <summary>Once a frame: applies the waiting packets whose objects exist now, and drops the ones that waited too long.</summary>
	public void Pump() {
		if (_waiting.Count == 0) return;
		ScanIfDue();
		float now = Time.unscaledTime;
		_ready.Clear();
		_gone.Clear();
		foreach (var kv in _waiting) {
			if (Lookup(kv.Key, out var found)) _ready.Add((kv.Key, kv.Value, found));
			else if (now > kv.Value.Until) _gone.Add((kv.Key, kv.Value));
		}
		foreach (var r in _ready) _waiting.Remove(r.Key);
		foreach (var g in _gone) _waiting.Remove(g.Key);
		foreach (var r in _ready) r.Packet.Apply(r.Found);
		foreach (var g in _gone) g.Packet.Expired?.Invoke();
	}

	/// <summary>A level change destroys its objects: packets of the old level must not reach the new one.</summary>
	public void Reset() {
		_waiting.Clear();
		_byKey.Clear();
		_lastScan = float.NegativeInfinity;
	}

	private bool ScanIfDue() {
		float now = Time.unscaledTime;
		if (now - _lastScan < MIN_SCAN_INTERVAL) return false;
		_lastScan = now;
		_byKey.Clear();
		foreach (var obj in UnityEngine.Object.FindObjectsOfType<T>(true)) {
			ulong objKey = _keyOf(obj);
			if (!_byKey.ContainsKey(objKey)) _byKey.Add(objKey, obj);
		}
		return true;
	}

	private bool Lookup(ulong key, out T found) {
		found = default!;
		if (!_byKey.TryGetValue(key, out var candidate)) return false;
		UnityEngine.Object alive = candidate; // Unity's null test: a destroyed object reads as null
		if (alive == null) return false;
		found = candidate;
		return true;
	}
}

internal interface ISyncIndex {
	void Pump();
	void Reset();
}

/// <summary>Every sync index: pumped once a frame, reset on a level change.</summary>
internal static class SyncIndexes {
	private static readonly List<ISyncIndex> _all = new();

	internal static void Add(ISyncIndex index) => _all.Add(index);

	internal static void PumpAll() {
		for (int i = 0; i < _all.Count; i++) _all[i].Pump();
	}

	internal static void ResetAll() {
		for (int i = 0; i < _all.Count; i++) _all[i].Reset();
	}
}
