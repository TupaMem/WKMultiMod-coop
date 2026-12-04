using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Shared state of doors, toggles, levers and counters. The machine where the player acts runs the events (counter
/// thresholds, sounds, the door's own events); the others receive only the resulting state and apply it silently, so
/// nothing runs twice. A lever's snap events run only on the machine that holds it.
/// <para>
/// Late join: a client asks the host for a snapshot of the current scene a moment after each scene load (and once
/// more later, in case the level was still loading); the host answers with the state of every synced object.
/// </para>
/// </summary>
public class DeviceSync : Singleton<DeviceSync>, ISyncModule {
	public const byte KIND_DOOR = 22;          // ulong key, bool open
	public const byte KIND_TOGGLE = 23;        // ulong key, byte type (0 UT_Toggle, 1 CL_ToggleButton), bool on
	public const byte KIND_LEVER = 24;         // ulong key, float angle
	public const byte KIND_COUNTER = 25;       // ulong key, int count
	public const byte KIND_SNAPSHOT_REQ = 26;  // client -> host: send me the state of this scene
	public const byte KIND_SNAPSHOT = 27;      // host -> client: ushort count, entries (byte type, ulong key, value)

	private const byte T_DOOR = 0, T_UTOGGLE = 1, T_CTOGGLE = 2, T_LEVER = 3, T_COUNTER = 4, T_TIMER = 5;
	private const float LEVER_HZ = 0.1f;
	private const float LEVER_STEP = 0.5f;        // degrees before a lever angle is sent
	private const float REMOTE_LEVER_HOLD = 0.5f; // seconds a lever stays remote-driven after its last packet
	private const float REFRESH = 2f;
	private const float SNAPSHOT_FIRST = 2f;      // seconds after a scene load for the first request
	private const float SNAPSHOT_RETRY = 6f;      // and for the retry

	private static readonly AccessTools.FieldRef<UT_Door, bool> DoorOpen = AccessTools.FieldRefAccess<UT_Door, bool>("open");
	private static readonly AccessTools.FieldRef<UT_Toggle, bool> ToggleActive = AccessTools.FieldRefAccess<UT_Toggle, bool>("active");
	private static readonly AccessTools.FieldRef<CL_HoldLever, float> LeverAngle = AccessTools.FieldRefAccess<CL_HoldLever, float>("currentAngle");

	/// <summary>True while a remote state is being applied: no echo, and the object's events stay silent.</summary>
	public static bool Applying { get; private set; }

	internal static bool DoorIsOpenState(UT_Door door) => DoorOpen(door);
	internal static bool ToggleOnState(UT_Toggle toggle) => ToggleActive(toggle);

	private static readonly AccessTools.FieldRef<UT_Door, bool> LatchedRef = AccessTools.FieldRefAccess<UT_Door, bool>("latched");

	private sealed class PendingFinish {
		public UnityEvent Finish = null!, FinishOpen = null!, FinishClose = null!;
		public float Since;
	}

	// doors moved by a remote state: their finish events are held until the movement ends
	private readonly Dictionary<UT_Door, PendingFinish> _pendingFinish = new();
	private readonly Dictionary<ulong, CL_HoldLever> _levers = new();
	private readonly Dictionary<ulong, float> _leverLastSent = new();
	private readonly Dictionary<ulong, float> _remoteLeverTime = new();
	private readonly TickTimer _leverTick = new TickTimer(LEVER_HZ, true, staggered: true);
	private readonly TickTimer _refreshTick = new TickTimer(REFRESH, true, staggered: true);
	// packet handlers find these by key: a scene search per packet would stall the frame
	private readonly SyncIndex<UT_Door> _doors = new(d => KeyOf(d));
	private readonly SyncIndex<UT_Toggle> _toggles = new(t => KeyOf(t));
	private readonly SyncIndex<CL_ToggleButton> _toggleButtons = new(b => KeyOf(b));
	private readonly SyncIndex<UT_Counter> _counters = new(c => KeyOf(c));
	private readonly SyncIndex<CL_HoldLever> _leverIndex = new(l => KeyOf(l));
	private float _snapshotAt = -1f;
	private int _snapshotLeft;

	public string ModuleName => "DeviceSync";
	public bool IsEnabled { get; set; } = true;

	private DeviceSync() { }

	public void OnResetMap() {
		_levers.Clear();
		_leverLastSent.Clear();
		_remoteLeverTime.Clear();
		_snapshotLeft = 2;
		_snapshotAt = Time.unscaledTime + SNAPSHOT_FIRST;
	}

	public void OnLeave() => OnResetMap();
	public void OnEnd() => OnResetMap();

	private static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));

	/// <summary>A lever moved by another machine's packets recently: its snap events run over there.</summary>
	internal static bool IsRemoteDriven(CL_HoldLever lever) =>
		Instance._remoteLeverTime.TryGetValue(KeyOf(lever), out float t) && Time.unscaledTime - t < REMOTE_LEVER_HOLD;

	public void SyncUpdate(float deltaTime) {
		foreach (var kv in new List<KeyValuePair<UT_Door, PendingFinish>>(_pendingFinish)) {
			var door = kv.Key;
			bool done = door == null || LatchedRef(door) || Time.unscaledTime - kv.Value.Since > 120f;
			if (!done) continue;
			if (door != null) {
				door.finishEvent = kv.Value.Finish;
				door.finishOpenEvent = kv.Value.FinishOpen;
				door.finishCloseEvent = kv.Value.FinishClose;
			}
			_pendingFinish.Remove(door);
		}
		if (_snapshotLeft > 0 && Time.unscaledTime >= _snapshotAt && MPCore.CanSync) {
			// a client asks twice: once the level has had time to load, and once more in case it had not
			_snapshotLeft--;
			_snapshotAt = Time.unscaledTime + SNAPSHOT_RETRY;
			if (!MPSteamworks.IsHost) {
				var request = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.WorldStateSync);
				request.Put(KIND_SNAPSHOT_REQ);
				MPSteamworks.Instance.SendToHost(request, SendType.Reliable);
			}
		}
		if (_refreshTick.TryTick()) {
			_levers.Clear();
			foreach (var lever in UnityEngine.Object.FindObjectsOfType<CL_HoldLever>(true)) _levers[KeyOf(lever)] = lever;
		}
		if (!_leverTick.TryTick()) return;
		foreach (var kv in _levers) {
			var lever = kv.Value;
			if (lever == null || IsRemoteDriven(lever)) continue;
			float angle = LeverAngle(lever);
			if (_leverLastSent.TryGetValue(kv.Key, out float last) && Mathf.Abs(angle - last) < LEVER_STEP) continue;
			_leverLastSent[kv.Key] = angle;
			if (!MPCore.CanSync) continue;
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_LEVER);
			writer.Put(kv.Key);
			writer.Put(angle);
			MPSteamworks.Instance.Broadcast(writer, SendType.Unreliable);
		}
	}

	internal static void SendDoor(UT_Door door, bool open) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_DOOR);
		writer.Put(KeyOf(door));
		writer.Put(open);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	internal static void SendToggle(Component toggle, byte type, bool on) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_TOGGLE);
		writer.Put(KeyOf(toggle));
		writer.Put(type);
		writer.Put(on);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	internal static void SendCounter(UT_Counter counter) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_COUNTER);
		writer.Put(KeyOf(counter));
		writer.Put(counter.count);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	private static void ApplyDoor(UT_Door door, bool open) {
		var openEvent = door.openEvent;
		var closeEvent = door.closeEvent;
		var pending = Instance._pendingFinish;
		if (!pending.ContainsKey(door)) {
			pending[door] = new PendingFinish { Finish = door.finishEvent, FinishOpen = door.finishOpenEvent, FinishClose = door.finishCloseEvent, Since = Time.unscaledTime };
		}
		door.finishEvent = new UnityEvent();
		door.finishOpenEvent = new UnityEvent();
		door.finishCloseEvent = new UnityEvent();
		Applying = true;
		try {
			door.openEvent = new UnityEvent();
			door.closeEvent = new UnityEvent();
			if (open) door.Open(); else door.Close();
		} finally {
			door.openEvent = openEvent;
			door.closeEvent = closeEvent;
			Applying = false;
		}
	}

	private static void ApplyToggle(UT_Toggle toggle, bool on) {
		var activate = toggle.activateEvent;
		var deactivate = toggle.deactivateEvent;
		Applying = true;
		try {
			toggle.activateEvent = new UnityEvent();
			toggle.deactivateEvent = new UnityEvent();
			toggle.SetState(on);
		} finally {
			toggle.activateEvent = activate;
			toggle.deactivateEvent = deactivate;
			Applying = false;
		}
	}

	private static void ApplyCounter(UT_Counter counter, int value) {
		// counts and thresholds only: the threshold events ran where the count was reached
		counter.count = Mathf.Clamp(value, 0, counter.maxCount);
		foreach (var cE in counter.counterEvents) cE.hasRun = cE.activateCount <= counter.count;
	}

	private void ApplyLever(ulong key, float angle) {
		_leverIndex.Apply(key, lever => {
			_remoteLeverTime[key] = Time.unscaledTime;
			LeverFields.ApplyRemote(lever, angle);
		});
	}

	private static void SetToggleButton(CL_ToggleButton button, bool on) {
		Applying = true;
		try { button.SetStateWithoutEvent(on); } finally { Applying = false; }
	}

	/// <summary>Host: the state of every synced object in this scene, for one client.</summary>
	private void SendSnapshot(IDType target) {
		var entries = new List<Action<DataWriter>>();
		foreach (var d in UnityEngine.Object.FindObjectsOfType<UT_Door>(true)) {
			ulong key = KeyOf(d); bool open = DoorIsOpenState(d);
			entries.Add(w => { w.Put(T_DOOR); w.Put(key); w.Put(open); });
		}
		foreach (var t in UnityEngine.Object.FindObjectsOfType<UT_Toggle>(true)) {
			ulong key = KeyOf(t); bool on = ToggleOnState(t);
			entries.Add(w => { w.Put(T_UTOGGLE); w.Put(key); w.Put(on); });
		}
		foreach (var b in UnityEngine.Object.FindObjectsOfType<CL_ToggleButton>(true)) {
			ulong key = KeyOf(b); bool on = b.state;
			entries.Add(w => { w.Put(T_CTOGGLE); w.Put(key); w.Put(on); });
		}
		foreach (var l in UnityEngine.Object.FindObjectsOfType<CL_HoldLever>(true)) {
			ulong key = KeyOf(l); float angle = LeverAngle(l);
			entries.Add(w => { w.Put(T_LEVER); w.Put(key); w.Put(angle); });
		}
		foreach (var c in UnityEngine.Object.FindObjectsOfType<UT_Counter>(true)) {
			ulong key = KeyOf(c); int count = c.count;
			entries.Add(w => { w.Put(T_COUNTER); w.Put(key); w.Put(count); });
		}
		foreach (var t in UnityEngine.Object.FindObjectsOfType<UT_Timer>(true)) {
			ulong key = TimerSync.KeyOf(t);
			var (running, left, fired) = TimerSync.ViewOf(t);
			entries.Add(w => { w.Put(T_TIMER); w.Put(key); w.Put(running); w.Put(left); w.Put((ulong)fired); });
		}
		var writer = GetWriter(MPSteamworks.UserSteamId, target, PacketType.WorldStateSync);
		writer.Put(KIND_SNAPSHOT);
		writer.Put((ushort)Math.Min(entries.Count, ushort.MaxValue));
		foreach (var write in entries) write(writer);
		MPSteamworks.Instance.SendToPeer(target, writer, SendType.Reliable);
		MPMain.LogInfo($"[DeviceSync] snapshot to {target}: {entries.Count} objects");
	}

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			if (kind == KIND_SNAPSHOT_REQ) {
				if (MPSteamworks.IsHost && senderId != MPSteamworks.UserSteamId) SendSnapshot(senderId);
				return;
			}
			if (kind == KIND_SNAPSHOT) {
				ushort count = reader.GetUShort();
				for (int i = 0; i < count; i++) {
					byte type = reader.GetByte();
					ulong key = reader.GetULong();
					ApplySnapshotEntry(type, key, reader);
				}
				return;
			}
			ulong target = reader.GetULong();
			if (kind == KIND_DOOR) {
				bool open = reader.GetBool();
				_doors.Apply(target, door => ApplyDoor(door, open));
				return;
			}
			if (kind == KIND_TOGGLE) {
				byte type = reader.GetByte();
				bool on = reader.GetBool();
				if (type == 0) {
					_toggles.Apply(target, toggle => ApplyToggle(toggle, on));
				} else {
					_toggleButtons.Apply(target, button => SetToggleButton(button, on));
				}
				return;
			}
			if (kind == KIND_LEVER) {
				ApplyLever(target, reader.GetFloat());
				return;
			}
			if (kind == KIND_COUNTER) {
				int value = reader.GetInt();
				_counters.Apply(target, counter => ApplyCounter(counter, value));
			}
		} catch (Exception ex) {
			MPMain.LogError($"[DeviceSync] packet {kind}: {ex}");
		}
	}

	/// <summary>Reads one snapshot entry (always consumes its value) and applies it to the object with that key.</summary>
	private void ApplySnapshotEntry(byte type, ulong key, DataReader reader) {
		switch (type) {
			case T_DOOR: {
				bool open = reader.GetBool();
				_doors.Apply(key, d => ApplyDoor(d, open));
				break;
			}
			case T_UTOGGLE: {
				bool on = reader.GetBool();
				_toggles.Apply(key, t => ApplyToggle(t, on));
				break;
			}
			case T_CTOGGLE: {
				bool on = reader.GetBool();
				_toggleButtons.Apply(key, b => SetToggleButton(b, on));
				break;
			}
			case T_LEVER: {
				ApplyLever(key, reader.GetFloat());
				break;
			}
			case T_TIMER: {
				bool running = reader.GetBool();
				float left = reader.GetFloat();
				ulong fired = reader.GetULong();
				TimerSync.TimerIndex.Apply(key, t => { if (!TimerSync.IsOwner(t)) TimerSync.ApplyState(t, running, left, (uint)fired); });
				break;
			}
			case T_COUNTER: {
				int value = reader.GetInt();
				_counters.Apply(key, c => ApplyCounter(c, value));
				break;
			}
			default:
				throw new InvalidOperationException($"unknown snapshot type {type}");
		}
	}
}

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Open))]
public static class Patch_DeviceSync_DoorOpen {
	private static bool Prefix(UT_Door __instance, out bool __state) { __state = DeviceSync.DoorIsOpenState(__instance); return true; }
	private static void Postfix(UT_Door __instance, bool __state) {
		if (!DeviceSync.Applying && !ButtonSync.Applying && !__state && DeviceSync.DoorIsOpenState(__instance)) DeviceSync.SendDoor(__instance, true);
	}
}

[HarmonyPatch(typeof(UT_Door), nameof(UT_Door.Close))]
public static class Patch_DeviceSync_DoorClose {
	private static bool Prefix(UT_Door __instance, out bool __state) { __state = DeviceSync.DoorIsOpenState(__instance); return true; }
	private static void Postfix(UT_Door __instance, bool __state) {
		if (!DeviceSync.Applying && !ButtonSync.Applying && __state && !DeviceSync.DoorIsOpenState(__instance)) DeviceSync.SendDoor(__instance, false);
	}
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.SetState))]
public static class Patch_DeviceSync_UTToggle {
	private static void Postfix(UT_Toggle __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 0, DeviceSync.ToggleOnState(__instance));
	}
}

[HarmonyPatch(typeof(UT_Toggle), nameof(UT_Toggle.Toggle))]
public static class Patch_DeviceSync_UTToggleFlip {
	private static void Postfix(UT_Toggle __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 0, DeviceSync.ToggleOnState(__instance));
	}
}

[HarmonyPatch(typeof(CL_ToggleButton), nameof(CL_ToggleButton.SetState))]
public static class Patch_DeviceSync_ToggleButton {
	private static void Postfix(CL_ToggleButton __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 1, __instance.state);
	}
}

[HarmonyPatch(typeof(CL_ToggleButton), nameof(CL_ToggleButton.Interact), new Type[0])]
public static class Patch_DeviceSync_ToggleButtonPress {
	private static void Postfix(CL_ToggleButton __instance) {
		if (!DeviceSync.Applying && !ButtonSync.Applying) DeviceSync.SendToggle(__instance, 1, __instance.state);
	}
}

// snap events (counters, door openers) run where the lever is held, not where its angle arrives
[HarmonyPatch(typeof(CL_HoldLever.SnapPoint), nameof(CL_HoldLever.SnapPoint.OnEnterState))]
public static class Patch_DeviceSync_SnapEnter {
	private static bool Prefix(CL_HoldLever lever) => !DeviceSync.IsRemoteDriven(lever);
}

[HarmonyPatch(typeof(CL_HoldLever.SnapPoint), nameof(CL_HoldLever.SnapPoint.OnExitState))]
public static class Patch_DeviceSync_SnapExit {
	private static bool Prefix(CL_HoldLever lever) => !DeviceSync.IsRemoteDriven(lever);
}

/// <summary>A lever set from a remote angle keeps no speed of its own, or it keeps turning after the sender stops.</summary>
internal static class LeverFields {
	private static readonly AccessTools.FieldRef<CL_HoldLever, float> AngleVelocityRef = AccessTools.FieldRefAccess<CL_HoldLever, float>("angleVelocity");
	private static readonly AccessTools.FieldRef<CL_HoldLever, float> LastAngleRef = AccessTools.FieldRefAccess<CL_HoldLever, float>("lastAngle");
	private static readonly AccessTools.FieldRef<CL_HoldLever, float> SmoothVelocityRef = AccessTools.FieldRefAccess<CL_HoldLever, float>("smoothVelocity");

	/// <summary>
	/// ForceAngle jumps the angle. The lever's update reads the last frame's angle change as a speed and keeps moving its
	/// target by that speed, so a jump becomes a spin that does not stop. Two machines that pass the angle back and forth
	/// keep each other turning. Clearing the speed makes the received angle the final one.
	/// </summary>
	internal static void ApplyRemote(CL_HoldLever lever, float angle) {
		lever.ForceAngle(angle);
		AngleVelocityRef(lever) = 0f;
		SmoothVelocityRef(lever) = 0f;
		LastAngleRef(lever) = angle;
	}
}
