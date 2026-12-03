using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Level timers (UT_Timer). Each timer has one owner: the machine that last started, paused, stopped or reset it; the
/// host until someone does. Only the owner runs the timer's events. The others count the same time locally and take
/// the owner's running state, time left and fired events. The results of the events (doors, toggles, counters) are
/// synced by their own modules.
/// </summary>
public class TimerSync : Singleton<TimerSync>, ISyncModule {
	public const byte KIND_TIMER = 28; // ulong key, bool running, float time left, ulong fired-events mask

	private const float HEARTBEAT = 0.5f; // a running timer's state is re-sent this often, so a clock that drifted is corrected
	private const float REFRESH = 2f;
	private const float OWNER_QUIET = 3f; // seconds without a state before a non-host owner gives the timer back to the host

	/// <summary>True while a timer is changed by a remote state or a remote replay: such a change is not claimed.</summary>
	public static bool Applying { get; private set; }

	private sealed class Entry {
		public IDType Owner;
		public float LastFromOwner = -999f;
	}

	private readonly Dictionary<ulong, Entry> _entries = new();
	// packet handlers find timers here: a scene search per packet would stall the frame
	internal static readonly SyncIndex<UT_Timer> TimerIndex = new(t => KeyOf(t));
	/// <summary>What this machine last sent for each timer it owns, by the timer's instance id.</summary>
	private sealed class Sent {
		public uint Fired;
		public float At = -999f;
	}
	private readonly Dictionary<int, Sent> _sent = new();
	/// <summary>Sync key of each timer, by instance id (a key walks the hierarchy path, so it is built once).</summary>
	private readonly Dictionary<int, ulong> _keys = new();
	private readonly TickTimer _refreshTick = new TickTimer(REFRESH, true, staggered: true);

	public string ModuleName => "TimerSync";
	public bool IsEnabled { get; set; } = true;

	private TimerSync() { }

	public void OnResetMap() { _entries.Clear(); _sent.Clear(); _keys.Clear(); }
	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	internal static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));

	private IDType OwnerOf(ulong key) {
		if (_entries.TryGetValue(key, out var e)) return e.Owner;
		return MPSteamworks.Instance.HostSteamId;
	}

	/// <summary>True when this machine runs the timer's events (or when there is no session).</summary>
	internal static bool IsOwner(UT_Timer timer) {
		if (!MPCore.CanSync) return true;
		return Instance.OwnerOf(Instance.CachedKey(timer)) == MPSteamworks.UserSteamId;
	}

	private static uint FiredMask(UT_Timer timer) {
		uint mask = 0;
		for (int i = 0; i < timer.otherEvents.Count && i < 32; i++) {
			if (timer.otherEvents[i].hasRun) mask |= 1u << i;
		}
		return mask;
	}

	private static void ApplyFired(UT_Timer timer, uint mask) {
		for (int i = 0; i < timer.otherEvents.Count && i < 32; i++) {
			timer.otherEvents[i].hasRun = (mask & (1u << i)) != 0;
		}
	}

	/// <summary>Takes the timer after a local start, pause, stop or reset, and tells the others.</summary>
	internal void Claim(UT_Timer timer) {
		ulong key = CachedKey(timer);
		if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry();
		e.Owner = MPSteamworks.UserSteamId;
		e.LastFromOwner = Time.unscaledTime;
		SendRecorded(timer);
	}

	private static void Send(ulong key, UT_Timer timer) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(TimerSync.KIND_TIMER);
		writer.Put(key);
		writer.Put(TimerFields.IsRunning(timer));
		writer.Put(TimerFields.TimeLeft(timer));
		writer.Put((ulong)FiredMask(timer));
		MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
	}

	/// <summary>Sets a timer from a state without running its events.</summary>
	internal static void ApplyState(UT_Timer timer, bool running, float timeLeft, uint fired) {
		Applying = true;
		try {
			TimerFields.SetRunning(timer, running);
			TimerFields.SetTimeLeft(timer, timeLeft);
			ApplyFired(timer, fired);
		} finally {
			Applying = false;
		}
	}

	/// <summary>Snapshot entry for a late joiner: this machine's view of the timer.</summary>
	internal static (bool running, float timeLeft, uint fired) ViewOf(UT_Timer timer) =>
		(TimerFields.IsRunning(timer), TimerFields.TimeLeft(timer), FiredMask(timer));

	public void SyncUpdate(float deltaTime) {
		// only the owner reassignment runs here; the sends come from each timer's own update (OwnerTick)
		if (!_refreshTick.TryTick()) return;
		var host = MPSteamworks.Instance.HostSteamId;
		foreach (var kv in _entries) {
			if (kv.Value.Owner != host && Time.unscaledTime - kv.Value.LastFromOwner > OWNER_QUIET) kv.Value.Owner = host;
		}
	}

	/// <summary>
	/// Runs after the game's own update of a timer, on the machine that owns it. Sends the timer when its fired events changed,
	/// and once per HEARTBEAT while it runs. Starts, pauses, stops and resets are sent by their own patches (Claim).
	/// </summary>
	internal void OwnerTick(UT_Timer timer) {
		if (!MPCore.CanSync) return;
		var sent = SentOf(timer);
		bool heartbeat = TimerFields.IsRunning(timer) && Time.unscaledTime - sent.At >= HEARTBEAT;
		if (FiredMask(timer) == sent.Fired && !heartbeat) return;
		SendRecorded(timer);
	}

	private Sent SentOf(UT_Timer timer) {
		int id = timer.GetInstanceID();
		if (!_sent.TryGetValue(id, out var sent)) _sent[id] = sent = new Sent();
		return sent;
	}

	private void SendRecorded(UT_Timer timer) {
		var sent = SentOf(timer);
		sent.Fired = FiredMask(timer);
		sent.At = Time.unscaledTime;
		Send(CachedKey(timer), timer);
	}

	/// <summary>The timer's sync key, built once per timer: the key walks the whole hierarchy path.</summary>
	private ulong CachedKey(UT_Timer timer) {
		int id = timer.GetInstanceID();
		if (!_keys.TryGetValue(id, out var key)) _keys[id] = key = KeyOf(timer);
		return key;
	}

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			ulong key = reader.GetULong();
			bool running = reader.GetBool();
			float timeLeft = reader.GetFloat();
			ulong fired = reader.GetULong();
			if (senderId == MPSteamworks.UserSteamId) return;
			if (!_entries.TryGetValue(key, out var e)) _entries[key] = e = new Entry();
			e.Owner = senderId;
			e.LastFromOwner = Time.unscaledTime;
			if (TimerIndex.TryGet(key, out var t)) ApplyState(t, running, timeLeft, (uint)fired);
		} catch (Exception ex) {
			MPMain.LogError($"[TimerSync] packet: {ex}");
		}
	}
}

/// <summary>Timer fields that the vanilla class keeps private.</summary>
internal static class TimerFields {
	private static readonly AccessTools.FieldRef<UT_Timer, bool> RunningRef = AccessTools.FieldRefAccess<UT_Timer, bool>("running");
	private static readonly AccessTools.FieldRef<UT_Timer, float> CurTimeRef = AccessTools.FieldRefAccess<UT_Timer, float>("curTime");

	internal static bool IsRunning(UT_Timer t) => RunningRef(t);
	internal static float TimeLeft(UT_Timer t) => CurTimeRef(t);
	internal static void SetRunning(UT_Timer t, bool running) => RunningRef(t) = running;
	internal static void SetTimeLeft(UT_Timer t, float left) => CurTimeRef(t) = left;
	internal static void Count(UT_Timer t, float dt) => CurTimeRef(t) -= dt;
}

/// <summary>A non-owner counts the time silently: no events run here, the owner's state corrects the count.</summary>
[HarmonyPatch(typeof(UT_Timer), "Update")]
public static class Patch_TimerSync_Update {
	private static bool Prefix(UT_Timer __instance) {
		if (TimerSync.IsOwner(__instance)) return true;
		if (TimerFields.IsRunning(__instance)) TimerFields.Count(__instance, __instance.unscaledTime ? Time.unscaledDeltaTime : Time.deltaTime);
		return false;
	}

	// the game's own update has run on the owner: sends what changed (fired events, and a heartbeat while running)
	private static void Postfix(UT_Timer __instance) {
		if (TimerSync.IsOwner(__instance)) TimerSync.Instance.OwnerTick(__instance);
	}
}

[HarmonyPatch(typeof(UT_Timer), nameof(UT_Timer.Play))]
public static class Patch_TimerSync_Play {
	private static void Postfix(UT_Timer __instance) { if (!ButtonSync.Applying && !TimerSync.Applying) TimerSync.Instance.Claim(__instance); }
}

[HarmonyPatch(typeof(UT_Timer), nameof(UT_Timer.Pause))]
public static class Patch_TimerSync_Pause {
	private static void Postfix(UT_Timer __instance) { if (!ButtonSync.Applying && !TimerSync.Applying) TimerSync.Instance.Claim(__instance); }
}

[HarmonyPatch(typeof(UT_Timer), nameof(UT_Timer.Stop))]
public static class Patch_TimerSync_Stop {
	private static void Postfix(UT_Timer __instance) { if (!ButtonSync.Applying && !TimerSync.Applying) TimerSync.Instance.Claim(__instance); }
}

[HarmonyPatch(typeof(UT_Timer), nameof(UT_Timer.Reset))]
public static class Patch_TimerSync_Reset {
	private static void Postfix(UT_Timer __instance) { if (!ButtonSync.Applying && !TimerSync.Applying) TimerSync.Instance.Claim(__instance); }
}
