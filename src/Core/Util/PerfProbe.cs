using System;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using WKMPMod.Core;

namespace WKMPMod.Util;

/// <summary>
/// Frame timing of the mod's own work. Pieces of work that take longer than SLOW_MS are noted during a frame. When a frame
/// is longer than SPIKE_MS, the spike is logged together with the noted pieces, so a slowdown can be pinned to a module from
/// the log. At most one spike is logged per second.
/// </summary>
public static class PerfProbe {
	public const double SLOW_MS = 4.0;
	public const double SPIKE_MS = 50.0;
	private const float LOG_INTERVAL = 1f;
	private const int MAX_NOTES_CHARS = 600;

	private static readonly StringBuilder _notes = new();
	private static float _lastLog = -LOG_INTERVAL;
	private static int _lastGcCount;

	/// <summary>Incoming network messages waiting for the mod, set once per frame by the network layer.</summary>
	public static int NetQueue;

	public static long Now() => Stopwatch.GetTimestamp();

	public static double MsSince(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

	/// <summary>Notes a piece of work that took <paramref name="ms"/> milliseconds in the current frame.</summary>
	public static void Note(string what, double ms) {
		if (ms < SLOW_MS || _notes.Length > MAX_NOTES_CHARS) return;
		if (_notes.Length > 0) _notes.Append(", ");
		_notes.Append(what).Append(' ').Append(ms.ToString("F1")).Append(" ms");
	}

	/// <summary>
	/// Called once per frame. Unity's unscaled delta is the length of the frame that just ended, so the notes collected
	/// since the previous call belong to the frame it reports.
	/// </summary>
	public static void EndFrame() {
		double frameMs = Time.unscaledDeltaTime * 1000.0;
		if (frameMs >= SPIKE_MS && Time.unscaledTime - _lastLog >= LOG_INTERVAL) {
			_lastLog = Time.unscaledTime;
			string notes = _notes.Length > 0 ? _notes.ToString() : "no mod work above the threshold";
			int gc = GC.CollectionCount(0);
			MPMain.LogInfo($"[MP Perf] frame {frameMs:F0} ms, net queue {NetQueue}, gc {gc - _lastGcCount}, heap {GC.GetTotalMemory(false) / 1048576} MB: {notes}");
			_lastGcCount = gc;
		}
		_notes.Clear();
	}
}
