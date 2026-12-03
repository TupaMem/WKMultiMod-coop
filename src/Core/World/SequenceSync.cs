using HarmonyLib;
using Steamworks.Data;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using System.Reflection.Emit;
using UnityEngine;
using UnityEngine.Events;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;

namespace WKMPMod.World;

/// <summary>
/// Progress sequences (Sequence_Core_Eraser). The machine whose player presses the step runs it and sends its index;
/// the others run the same step: the random button choice comes from a stream seeded by the run, the step and the
/// index, so every machine picks the same buttons. Step events (the door and light effects) run only where the
/// step was pressed; the automatic steps that follow inherit that choice.
/// </summary>
public static class SequenceSync {
	public const byte KIND_SEQUENCE = 29; // ulong key, int index entered

	/// <summary>Random stream of the step being run (read by the coroutine through the transpiled calls).</summary>
	internal static PcgRandom Rng;
	/// <summary>The step being run came from another machine: its events stay silent here.</summary>
	internal static bool Silent;
	/// <summary>Set while a remote index is applied, so the step is not sent back.</summary>
	internal static bool RemoteRun;

	private static readonly AccessTools.FieldRef<Sequence_Core_Eraser, int> CurrentProgress =
		AccessTools.FieldRefAccess<Sequence_Core_Eraser, int>("currentProgress");

	internal static ulong KeyOf(Component c) => MPUtil.Hash64(MPUtil.BuildFullPath(c.transform));
	// packet handlers find sequences here: a scene search per packet would stall the frame
	private static readonly SyncIndex<Sequence_Core_Eraser> _sequences = new(s => KeyOf(s));

	internal static int IndexOf(Sequence_Core_Eraser seq) => CurrentProgress(seq);

	internal static void SetIndex(Sequence_Core_Eraser seq, int index) => CurrentProgress(seq) = index;

	/// <summary>The stream for one step: the run's seed mixed with the step index.</summary>
	internal static PcgRandom StreamFor(Sequence_Core_Eraser seq, int index) {
		var rng = CL_GameManager.GetSeededRandom(seq.transform);
		for (int i = 0; i <= Mathf.Max(0, index); i++) rng = rng.NextRng();
		return rng;
	}

	public static int RangeInt(int min, int max) => Rng.NextRange(min, max);
	public static float RangeFloat(float min, float max) => Rng.NextRangeF(min, max);

	public static void InvokeStepEvent(UnityEvent ev) {
		if (!Silent && ev != null) ev.Invoke();
	}

	internal static void SendIndex(Sequence_Core_Eraser seq, int index) {
		if (!MPCore.CanSync) return;
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_SEQUENCE);
		writer.Put(KeyOf(seq));
		writer.Put(index);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	public static void HandlePacket(DataReader reader) {
		ulong key = reader.GetULong();
		int index = reader.GetInt();
		if (!_sequences.TryGet(key, out var seq)) return;
		SetIndex(seq, index - 1);
		RemoteRun = true;
		try {
			seq.Progress();
		} finally {
			RemoteRun = false;
		}
	}
}

[HarmonyPatch(typeof(Sequence_Core_Eraser), nameof(Sequence_Core_Eraser.Progress))]
public static class Patch_SequenceSync_Progress {
	// the step goes out only when it was pressed here: not for the first step, not for an automatic follow-up, not for a
	// step that arrived from another machine
	private static bool Prefix(Sequence_Core_Eraser __instance, out (int index, bool send) __state) {
		int prev = SequenceSync.IndexOf(__instance);
		int index = prev + 1;
		__state = (index, false);
		if (ButtonSync.Applying) return false; // a remote replay of a step button: the step arrives as its own packet
		bool prevAuto = prev >= 0 && __instance.progressEvents.Count > prev && __instance.progressEvents[prev].automaticallyProgress;
		bool followUp = prevAuto && !SequenceSync.RemoteRun;
		SequenceSync.Rng = SequenceSync.StreamFor(__instance, index);
		SequenceSync.Silent = SequenceSync.RemoteRun || (followUp && SequenceSync.Silent);
		__state = (index, !SequenceSync.RemoteRun && !prevAuto && index >= 1);
		return true;
	}

	private static void Postfix(Sequence_Core_Eraser __instance, (int index, bool send) __state) {
		if (__state.send) SequenceSync.SendIndex(__instance, __state.index);
	}
}

/// <summary>The step's random choices use the shared stream, and its step events go through the silence check.</summary>
[HarmonyPatch]
public static class Patch_SequenceSync_Animation {
	// Animation is a local function of Progress: its state machine is compiled as "<<Progress>g__Animation|N>d", nested
	// under a closure class, so it is searched for in the whole assembly
	private static IEnumerable<MethodBase> TargetMethods() {
		Type[] types;
		try {
			types = typeof(Sequence_Core_Eraser).Assembly.GetTypes();
		} catch (ReflectionTypeLoadException ex) {
			types = ex.Types.Where(t => t != null).ToArray();
		}
		foreach (var type in types) {
			if (!type.Name.Contains("g__Animation") || !(type.FullName ?? "").Contains("Sequence_Core_Eraser")) continue;
			var move = type.GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
			if (move != null) yield return move;
		}
	}

	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
		var rangeInt = AccessTools.Method(typeof(SequenceSync), nameof(SequenceSync.RangeInt));
		var rangeFloat = AccessTools.Method(typeof(SequenceSync), nameof(SequenceSync.RangeFloat));
		var invokeStep = AccessTools.Method(typeof(SequenceSync), nameof(SequenceSync.InvokeStepEvent));
		foreach (var ins in instructions) {
			if (ins.operand is MethodInfo mi) {
				if (mi.DeclaringType == typeof(UnityEngine.Random) && mi.Name == "Range") {
					ins.operand = mi.GetParameters()[0].ParameterType == typeof(int) ? rangeInt : rangeFloat;
				} else if (mi.DeclaringType == typeof(UnityEvent) && mi.Name == nameof(UnityEvent.Invoke)) {
					ins.opcode = OpCodes.Call;
					ins.operand = invokeStep;
				}
			}
			yield return ins;
		}
	}
}
