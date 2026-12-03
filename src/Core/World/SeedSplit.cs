using HarmonyLib;
using Newtonsoft.Json;
using Steamworks;
using Steamworks.Data;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;
using WKMPMod.Components;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.NetWork;
using WKMPMod.Util;
using static WKMPMod.Data.MPWriterPool;
using static WorldLoader;
using Object = UnityEngine.Object;

namespace WKMPMod.World;

/// <summary>
/// Master seed / client seed split.
/// <para>
/// The master seed (WorldLoader.seed, shared by the host) keeps deciding the map: route, geometry, handholds,
/// enemies, events and whether a vending machine exists. Every player also has a client seed:
/// <list type="bullet">
/// <item>personal content (vending stock, perk station cards, Rho altar, artifact reactor) uses only the own client seed;</item>
/// <item>tile loot (items, supply crates, currency roaches) is rolled once per client seed and the results are summed,
/// so every player sees the same union of everyone's loot, copies slightly apart.</item>
/// </list>
/// Which client seeds count for a tile is fixed by "seed epochs" the host publishes in the lobby: a player who joins
/// mid-run only adds loot to tiles that nobody has started yet.
/// </para>
/// </summary>
public class SeedSplit : Singleton<SeedSplit>, ISyncModule {
	#region[Data]

	[Serializable]
	public class Epoch {
		public int from;                       // first root-route level ordinal this epoch applies to
		public List<ulong> ids = new();        // steam ids, sorted
		public List<int> seeds = new();        // client seeds, same order as ids
	}

	[Serializable]
	public class EpochTable {
		public int master;                     // master seed the table belongs to
		public List<Epoch> epochs = new();
	}

	public const string LOBBY_FLAG = "seed split";          // host has this feature
	public const string LOBBY_EPOCHS = "seed epochs";       // EpochTable json
	public const string MEMBER_SEED = "client seed";        // own client seed
	public const string MEMBER_MAX_LEVEL = "max level";     // highest level ordinal whose content this client started

	private const int EPOCH_MARGIN = 2;                     // levels between the furthest started level and a new epoch

	private int _ownSeed;
	private int _maxStartedOrdinal = -1;
	private int _publishedMaxOrdinal = -1;
	private string? _epochJson;
	private EpochTable? _epochTable;
	private readonly TickTimer _tick = new TickTimer(1f, true, staggered: true);

	public string ModuleName => "SeedSplit";
	public bool IsEnabled { get; set; } = true;

	private SeedSplit() {
		EventBusNet.OnLobbyEntered += _ => OnLobbyEntered();
	}

	#endregion

	#region[State]

	/// <summary>Feature active: in a lobby whose host runs this version.</summary>
	public static bool Active {
		get {
			if (!MPCore.IsInLobby) return false;
			if (MPSteamworks.IsHost) return true;
			return MPSteamworks.Instance?.LobbyData?.ContainsKey(LOBBY_FLAG) == true;
		}
	}

	public int OwnSeed {
		get {
			if (_ownSeed == 0) _ownSeed = NewSeed();
			return _ownSeed;
		}
	}

	private static int CurrentMaster => WorldLoader.instance != null ? WorldLoader.instance.seed : 0;

	private static int NewSeed() {
		int s;
		do { s = Guid.NewGuid().GetHashCode(); } while (s == 0);
		return s;
	}

	private void OnLobbyEntered() {
		_ownSeed = NewSeed();
		_maxStartedOrdinal = _publishedMaxOrdinal = -1;
		MPSteamworks.Instance.SetMemberData(MEMBER_SEED, _ownSeed.ToString());
		if (MPSteamworks.IsHost) MPSteamworks.Instance.SetLobbyData(LOBBY_FLAG, "1");
	}

	public void OnResetMap() {
		_maxStartedOrdinal = _publishedMaxOrdinal = -1;
		_ordinalCache.Clear();
		_rolls = new ConditionalWeakTable<object, PcgRandom[]>();
		ClearRoaches();
	}

	public void OnLeave() {
		OnResetMap();
		_epochJson = null;
		_epochTable = null;
	}

	public void OnEnd() => OnLeave();

	public void ReadyUpdate(float deltaTime) {
		if (!MPCore.IsInLobby || !_tick.TryTick()) return;
		// own seed and progress
		if (MPSteamworks.Instance.GetMemberData(MPSteamworks.UserSteamId, MEMBER_SEED) != OwnSeed.ToString())
			MPSteamworks.Instance.SetMemberData(MEMBER_SEED, OwnSeed.ToString());
		if (_maxStartedOrdinal > _publishedMaxOrdinal) {
			_publishedMaxOrdinal = _maxStartedOrdinal;
			MPSteamworks.Instance.SetMemberData(MEMBER_MAX_LEVEL, _maxStartedOrdinal.ToString());
		}
		if (MPSteamworks.IsHost) HostUpdateEpochs();
	}

	#endregion

	#region[Epochs]

	/// <summary>Current members that published a client seed, sorted by steam id.</summary>
	private Epoch CurrentMembers() {
		var e = new Epoch();
		foreach (var id in MPSteamworks.Instance.MemberIDs.OrderBy(x => x)) {
			int seed = 0;
			if (id == MPSteamworks.UserSteamId) seed = OwnSeed;
			else int.TryParse(MPSteamworks.Instance.GetMemberData(id, MEMBER_SEED), out seed);
			if (seed == 0) continue;
			e.ids.Add(id);
			e.seeds.Add(seed);
		}
		return e;
	}

	private static bool SameSet(Epoch a, Epoch b) => a.ids.SequenceEqual(b.ids) && a.seeds.SequenceEqual(b.seeds);

	private EpochTable? ReadTable() {
		string? raw = MPSteamworks.Instance?.LobbyData?.GetValueOrDefault(LOBBY_EPOCHS);
		if (string.IsNullOrEmpty(raw)) return null;
		if (raw != _epochJson) {
			_epochJson = raw;
			try { _epochTable = JsonConvert.DeserializeObject<EpochTable>(raw!); } catch (Exception ex) {
				_epochTable = null;
				MPMain.LogError($"[SeedSplit] bad epoch table: {ex.Message}");
			}
		}
		return _epochTable;
	}

	/// <summary>Host: start a fresh table for a new run (all current members from the first level).</summary>
	public void HostResetForRun(int masterSeed) {
		if (!MPSteamworks.IsHost) return;
		var table = new EpochTable { master = masterSeed };
		var members = CurrentMembers();
		members.from = 0;
		table.epochs.Add(members);
		Publish(table);
	}

	private void HostUpdateEpochs() {
		int master = CurrentMaster;
		if (master == 0) return;
		var table = ReadTable();
		if (table == null || table.master != master || table.epochs.Count == 0) {
			HostResetForRun(master);
			return;
		}
		var now = CurrentMembers();
		if (SameSet(table.epochs[table.epochs.Count - 1], now)) return;
		// boundary after the furthest level anybody has already started
		int furthest = _maxStartedOrdinal;
		foreach (var id in MPSteamworks.Instance.MemberIDs) {
			if (int.TryParse(MPSteamworks.Instance.GetMemberData(id, MEMBER_MAX_LEVEL), out int m) && m > furthest) furthest = m;
		}
		now.from = Math.Max(table.epochs[table.epochs.Count - 1].from, furthest + EPOCH_MARGIN);
		if (now.from == table.epochs[table.epochs.Count - 1].from) table.epochs[table.epochs.Count - 1] = now;
		else table.epochs.Add(now);
		MPMain.LogInfo($"[SeedSplit] epoch from level {now.from}: {now.ids.Count} client seeds");
		Publish(table);
	}

	private void Publish(EpochTable table) {
		string json = JsonConvert.SerializeObject(table);
		_epochJson = json;
		_epochTable = table;
		MPSteamworks.Instance.SetLobbyData(LOBBY_EPOCHS, json);
	}

	/// <summary>Client seeds that count for the given level ordinal (sorted by steam id). Never empty.</summary>
	public List<int> SeedsForOrdinal(int ordinal, bool shortcut = false) {
		var table = ReadTable();
		Epoch? chosen = null;
		if (table != null && table.master == CurrentMaster) {
			foreach (var e in table.epochs) if (ordinal < 0 || e.from <= ordinal) chosen = e;
		}
		chosen ??= CurrentMembers();
		// loot multiplies only by the players on the same route as the tile, not by the whole lobby
		var seeds = new List<int>();
		for (int i = 0; i < chosen.ids.Count && i < chosen.seeds.Count; i++) {
			if (OnShortcut(chosen.ids[i]) != shortcut) continue;
			seeds.Add(chosen.seeds[i]);
		}
		if (seeds.Count == 0) seeds.Add(OwnSeed);
		return seeds;
	}

	/// <summary>The player is in another coordinate frame (a shortcut that is not merged yet).</summary>
	private static bool OnShortcut(IDType id) =>
		id == MPSteamworks.UserSteamId ? MassSync.LocalOwnership : MassSync.Instance.IsSeparate(id);

	/// <summary>The tile belongs to a generated side branch (a shortcut), not to the root route.</summary>
	private static bool IsShortcutLevel(M_Level? level) {
		if (level == null || WorldLoader.instance == null) return false;
		var branch = WorldLoader.instance.GetBranchOfLevel(level);
		return branch != null && branch.generationBranch != null;
	}

	#endregion

	#region[Level ordinal]

	private static readonly AccessTools.FieldRef<LevelInfo, BranchInfo.LevelId> LevelIdRef =
		AccessTools.FieldRefAccess<LevelInfo, BranchInfo.LevelId>("levelID");
	private static readonly AccessTools.FieldRef<BranchInfo, List<BranchInfo.LevelId>> LevelIdsRef =
		AccessTools.FieldRefAccess<BranchInfo, List<BranchInfo.LevelId>>("levelIDs");

	private readonly Dictionary<M_Level, int> _ordinalCache = new();

	/// <summary>
	/// Position of a level on the root route (same on every client, map sync keeps routes equal).
	/// Levels of side branches use the ordinal of the root level the branch starts from. -1 if unknown.
	/// </summary>
	public int OrdinalOf(M_Level? level) {
		if (level == null || WorldLoader.instance == null) return -1;
		if (_ordinalCache.TryGetValue(level, out int cached)) return cached;
		int result = -1;
		try {
			var branch = WorldLoader.instance.GetBranchOfLevel(level);
			LevelInfo? info = branch?.levelTracker.FirstOrDefault(l => l != null && l.GetLevel() == level);
			for (int guard = 0; branch != null && info != null && guard < 16; guard++) {
				if (branch.parentLevel == null) {
					var ids = LevelIdsRef(branch);
					result = ids != null ? ids.IndexOf(LevelIdRef(info)) : -1;
					break;
				}
				info = branch.parentLevel;
				branch = info.branch;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] ordinal lookup failed: {ex.Message}");
		}
		if (result >= 0) _ordinalCache[level] = result;
		return result;
	}

	/// <summary>Client seeds for content under this transform; records progress for epoch boundaries.</summary>
	public List<int> SeedsFor(Transform t) {
		var level = t != null ? t.GetComponentInParent<M_Level>(true) : null;
		int ordinal = OrdinalOf(level);
		if (ordinal > _maxStartedOrdinal) _maxStartedOrdinal = ordinal;
		return SeedsForOrdinal(ordinal, IsShortcutLevel(level));
	}

	#endregion

	#region[RNG]

	public static ulong Mix(ulong inc, int clientSeed) {
		// splitmix64 over the vanilla stream id and the client seed
		ulong z = inc ^ (0x9E3779B97F4A7C15UL * (uint)clientSeed) ^ ((ulong)(uint)clientSeed << 32);
		z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
		z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
		return z ^ (z >> 31);
	}

	public static PcgRandom ForSeed(PcgRandom master, int clientSeed) => new PcgRandom { inc = Mix(master.inc, clientSeed) };

	// per-instance per-seed rng streams of summed consumers (advance across repeated Spawn calls like vanilla)
	private ConditionalWeakTable<object, PcgRandom[]> _rolls = new();

	/// <summary>
	/// Per-seed rng streams for a summed loot consumer. The seed set is fixed on first use.
	/// </summary>
	public PcgRandom[] Rolls(Component owner) {
		if (_rolls.TryGetValue(owner, out var arr)) return arr;
		var seeds = SeedsFor(owner.transform);
		PcgRandom master;
		using (new PersonalScope(false)) master = CL_GameManager.GetSeededRandom(owner.transform);
		arr = seeds.Select(s => ForSeed(master, s)).ToArray();
		_rolls.Add(owner, arr);
		return arr;
	}

	/// <summary>Deterministic offset of the i-th summed copy so copies do not sit inside each other.</summary>
	public static Vector3 CopyOffset(int i, float radius = 0.3f) {
		if (i <= 0) return Vector3.zero;
		float angle = i * 2.39996323f; // golden angle
		float r = radius * Mathf.Sqrt(i);
		return new Vector3(Mathf.Cos(angle) * r, 0.05f * i, Mathf.Sin(angle) * r);
	}

	// ---- personal content context: GetSeededRandom mixes in the own seed while depth > 0
	[ThreadStatic] private static int _personalDepth;
	[ThreadStatic] private static int _suppressDepth;
	public static bool InPersonal => _personalDepth > 0 && _suppressDepth == 0;
	public static void EnterPersonal() => _personalDepth++;
	public static void ExitPersonal() => _personalDepth = Math.Max(0, _personalDepth - 1);

	public readonly struct PersonalScope : IDisposable {
		private readonly bool _personal;
		public PersonalScope(bool personal) {
			_personal = personal;
			if (personal) _personalDepth++; else _suppressDepth++;
		}
		public void Dispose() {
			if (_personal) _personalDepth = Math.Max(0, _personalDepth - 1);
			else _suppressDepth = Math.Max(0, _suppressDepth - 1);
		}
	}

	#endregion

	#region[Loot and enemy classification]

	private static readonly Dictionary<SpawnTable, bool> _lootTables = new();
	private static readonly Dictionary<SpawnTable, bool> _enemyTables = new();

	public static bool IsLootPrefab(GameObject? prefab) {
		if (prefab == null) return false;
		if (prefab.GetComponentInChildren<Item_Object>(true) != null) return true;
		if (prefab.GetComponent<DEN_Roach>() != null) return true;
		string n = prefab.name;
		return n.StartsWith("Prop_SupplyCrate", StringComparison.Ordinal) || n.StartsWith("Prop_FlareCrate", StringComparison.Ordinal);
	}

	/// <summary>Players at run start, fixed so a late joiner does not change enemy counts mid-run.</summary>
	public static int RunPlayers {
		get {
			try {
				var data = MPGameModeManager.CurrentData;
				if (data != null && data.players > 0) return data.players;
				return Mathf.Max(1, MPSteamworks.Instance?.MemberIDs?.Count ?? 1);
			} catch {
				return 1;
			}
		}
	}

	/// <summary>
	/// Extra enemies for max(1, N/2): whole part minus the first spawn, fraction rolled from the
	/// master seed so every client adds the same amount.
	/// </summary>
	public static int ExtraEnemyCount(Component owner) {
		if (!Active || owner == null) return 0;
		// enemies multiply by the players on the spawner's own route, not the whole lobby
		float mult = Mathf.Max(1f, RouteCount(owner) / 2f);
		int extra = Mathf.FloorToInt(mult) - 1;
		float frac = mult - Mathf.Floor(mult);
		if (frac > 0.0001f) {
			try {
				// salted: the plain stream is the one the spawner's own chance check draws from first
				var rng = new PcgRandom { inc = Mix(CL_GameManager.GetSeededRandom(owner.transform).inc, 0x45AE11) };
				if (rng.NextF() < frac) extra++;
			} catch {
				// leave the deterministic part only
			}
		}
		return Mathf.Max(0, extra);
	}

	/// <summary>Players in the run on the same route as the spawner (main route or the spawner's shortcut); at least 1.</summary>
	public static int RouteCount(Component owner) {
		bool shortcut = IsShortcutLevel(owner.GetComponentInParent<M_Level>(true));
		int n = 0;
		foreach (var id in MPSteamworks.Instance.MemberIDs) {
			if (GhostSync.IsOutOfRun(id)) continue;
			bool onShortcut = id == MPSteamworks.UserSteamId ? MassSync.LocalOwnership : MassSync.Instance.IsSeparate(id);
			if (onShortcut == shortcut) n++;
		}
		return Mathf.Max(1, n);
	}

	public static bool IsEnemyPrefab(GameObject? prefab) {
		if (prefab == null) return false;
		if (prefab.GetComponentInChildren<Item_Object>(true) != null) return false;
		// roaches are Denizens too, but they are loot (summed per client seed), never scaled enemies
		if (prefab.GetComponentInChildren<DEN_Roach>(true) != null) return false;
		return prefab.GetComponentInChildren<AIGameEntity>(true) != null;
	}

	public static bool IsEnemyTable(SpawnTable? table) {
		if (table == null) return false;
		if (_enemyTables.TryGetValue(table, out bool v)) return v;
		v = table.spawnList != null && table.spawnList.Any(a => a?.prefabs != null && a.prefabs.Any(IsEnemyPrefab));
		_enemyTables[table] = v;
		return v;
	}

	public static bool IsEnemyId(string? id) {
		return !string.IsNullOrEmpty(id) && id!.StartsWith("Denizen_", StringComparison.Ordinal)
			&& !id.StartsWith("Denizen_Roach", StringComparison.Ordinal);
	}

	/// <summary>A spawn-chance wrapper that toggles a placed enemy rather than loot or a handhold.</summary>
	public static bool IsEnemyToggle(GameObject go) {
		if (go.GetComponentInChildren<AIGameEntity>(true) == null) return false;
		if (go.GetComponentInChildren<Item_Object>(true) != null) return false;
		if (go.GetComponentInChildren<M_Level>(true) != null) return false;
		foreach (var c in go.GetComponentsInChildren<UT_SpawnChance>(true))
			if (c.gameObject != go) return false;
		return true;
	}

	public static bool IsLootTable(SpawnTable? table) {
		if (table == null) return false;
		if (_lootTables.TryGetValue(table, out bool v)) return v;
		v = table.spawnList != null && table.spawnList.Any(a => a?.prefabs != null && a.prefabs.Any(IsLootPrefab));
		_lootTables[table] = v;
		return v;
	}

	public static bool IsLootId(string? id) {
		if (string.IsNullOrEmpty(id)) return false;
		return id!.StartsWith("Item_", StringComparison.Ordinal)
			|| id.StartsWith("Denizen_Roach", StringComparison.Ordinal)
			|| id.StartsWith("Prop_SupplyCrate", StringComparison.Ordinal)
			|| id.StartsWith("Prop_FlareCrate", StringComparison.Ordinal);
	}

	/// <summary>
	/// A UT_SpawnChance toggles loot when its object holds items and nothing that shapes the level or fights.
	/// </summary>
	public static bool IsLootToggle(GameObject go) {
		if (go.GetComponentInChildren<Item_Object>(true) == null) return false;
		if (go.GetComponentInChildren<CL_Handhold>(true) != null) return false;
		if (go.GetComponentInChildren<M_Level>(true) != null) return false;
		foreach (var e in go.GetComponentsInChildren<GameEntity>(true))
			if (e is not DEN_Roach) return false;
		// nested chance groups decide themselves
		foreach (var c in go.GetComponentsInChildren<UT_SpawnChance>(true))
			if (c.gameObject != go) return false;
		return true;
	}

	#endregion

	#region[Scene item ids for copies]

	/// <summary>
	/// Give every item of a summed copy a stable scene id derived from the original, independent of
	/// sibling order, so pickups sync between clients.
	/// </summary>
	public static void TagCopy(GameObject original, GameObject copy, int copyIndex) {
		var src = original.GetComponentsInChildren<Item_Object>(true);
		var dst = copy.GetComponentsInChildren<Item_Object>(true);
		for (int k = 0; k < src.Length && k < dst.Length; k++) {
			string path = MPUtil.BuildFullPath(src[k].transform);
			ulong id = MPUtil.Hash64($"sceneItem:{path}#copy{copyIndex}");
			var identity = dst[k].GetComponent<NetworkedItem>() ?? dst[k].gameObject.AddComponent<NetworkedItem>();
			identity.SetupIdentity(id, identity.prefabKey, default, ItemType.SceneItem, false);
		}
	}

	/// <summary>
	/// Give items (and roaches, which are items too) spawned at runtime by a summed spawner a scene id built from
	/// the spawner path, the client-seed index and the spawn index. Must run before their Start.
	/// </summary>
	public static void TagSpawned(Component spawner, int seedIndex, IEnumerable<GameObject> spawned) {
		string path = MPUtil.BuildFullPath(spawner.transform);
		int k = 0;
		foreach (var go in spawned) {
			if (go == null) continue;
			foreach (var item in go.GetComponentsInChildren<Item_Object>(true)) {
				ulong id = MPUtil.Hash64($"sceneItem:{path}#s{seedIndex}#{k++}");
				var identity = item.GetComponent<NetworkedItem>() ?? item.gameObject.AddComponent<NetworkedItem>();
				identity.SetupIdentity(id, identity.prefabKey, default, ItemType.SceneItem, false);
			}
			// basic roaches are not items (no Item_Object) and not currency: keep only the first roll's ones,
			// so summing client seeds does not multiply them; squishing is synced by key
			foreach (var roach in go.GetComponentsInChildren<DEN_Roach>(true)) {
				if (roach.GetComponent<Item_Object>() != null) continue;
				if (seedIndex > 0) {
					Object.Destroy(roach.gameObject);
					continue;
				}
				ulong id = MPUtil.Hash64($"roach:{path}#s{seedIndex}#{k++}");
				_roaches[id] = roach;
				_roachKeys[roach] = id;
			}
		}
	}

	public const byte KIND_ROACH_KILL = 16;

	private static readonly Dictionary<ulong, DEN_Roach> _roaches = new();
	private static readonly Dictionary<DEN_Roach, ulong> _roachKeys = new();
	[ThreadStatic] private static bool _applyingRemoteKill;

	/// <summary>Local squish of a basic roach: tell everyone.</summary>
	internal static void OnRoachKilled(DEN_Roach roach) {
		if (_applyingRemoteKill || !_roachKeys.TryGetValue(roach, out ulong id)) return;
		_roachKeys.Remove(roach);
		_roaches.Remove(id);
		var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
		writer.Put(KIND_ROACH_KILL);
		writer.Put(id);
		MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
	}

	public static void HandleRoachKill(DataReader reader) {
		ulong id = reader.GetULong();
		if (!_roaches.TryGetValue(id, out var roach)) return;
		_roaches.Remove(id);
		if (roach == null) return;
		_roachKeys.Remove(roach);
		_applyingRemoteKill = true;
		try { roach.Kill("remote"); } finally { _applyingRemoteKill = false; }
	}

	public static void ClearRoaches() {
		_roaches.Clear();
		_roachKeys.Clear();
	}

	/// <summary>Children of parent added after index 'from'.</summary>
	public static List<GameObject> NewChildren(Transform? parent, int from) {
		var list = new List<GameObject>();
		if (parent == null) return list;
		for (int i = Math.Max(0, from); i < parent.childCount; i++) list.Add(parent.GetChild(i).gameObject);
		return list;
	}

	#endregion

	#region[Vending break sync]

	public const byte KIND_VENDOR_BREAK = 15;

	private static readonly AccessTools.FieldRef<ENV_VendingMachine, bool> VendorDead =
		AccessTools.FieldRefAccess<ENV_VendingMachine, bool>("dead");

	private static readonly System.Reflection.MethodInfo VendorUpdateButtons =
		AccessTools.Method(typeof(ENV_VendingMachine), "UpdateButtons");

	/// <summary>Stable machine identity: the save id, or the scene path for vendors that have none.</summary>
	internal static string VendorKey(ENV_VendingMachine machine) {
		if (!string.IsNullOrEmpty(machine.vendorId)) return machine.vendorId;
		return MPUtil.BuildFullPath(machine.transform);
	}

	/// <summary>Remote break: render the machine broken without free buys; the breaker's loot arrives as dropped items.</summary>
	public static void HandleVendorPacket(DataReader reader) {
		try {
			string key = reader.GetString();
			if (string.IsNullOrEmpty(key) || !CL_GameManager.IsInGame()) return;
			// scene instances only: a prefab asset would match by id but not render the break
			foreach (var machine in UnityEngine.Object.FindObjectsOfType<ENV_VendingMachine>()) {
				if (machine == null || VendorKey(machine) != key) continue;
				MarkBroken(machine);
				return;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] vendor break: {ex}");
		}
	}

	private static void MarkBroken(ENV_VendingMachine machine) {
		if (VendorDead(machine)) return;
		VendorDead(machine) = true;
		var materials = machine.meshRenderer.materials;
		materials[machine.destroyedMaterialIndex] = machine.destroyedMaterial;
		machine.meshRenderer.SetMaterials(materials.ToList());
		try {
			machine.onDestroy?.Invoke();
			machine.GetComponent<UT_AudioClipHandler>()?.PlaySound("vending:destroy");
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] vendor onDestroy: {ex}");
		}
		VendorUpdateButtons.Invoke(machine, null);
	}

	#endregion
}

#region[Patches]

// Personal content: GetSeededRandom mixes in the own client seed inside these Start methods
[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.GetSeededRandom))]
public static class Patch_SeedSplit_GetSeededRandom {
	private static void Postfix(ref PcgRandom __result) {
		if (!SeedSplit.InPersonal || !SeedSplit.Active) return;
		__result = SeedSplit.ForSeed(__result, SeedSplit.Instance.OwnSeed);
	}
}

[HarmonyPatch]
public static class Patch_SeedSplit_PersonalStart {
	private static IEnumerable<System.Reflection.MethodBase> TargetMethods() {
		yield return AccessTools.Method(typeof(ENV_VendingMachine), "Start");
		yield return AccessTools.Method(typeof(OS_Computer_Interface), "Start");
		yield return AccessTools.Method(typeof(ENV_RhoAltar), "Start");
		yield return AccessTools.Method(typeof(ENV_ArtifactDevice), "Start");
	}
	private static void Prefix() => SeedSplit.EnterPersonal();
	private static Exception? Finalizer(Exception? __exception) {
		SeedSplit.ExitPersonal();
		return __exception;
	}
}

// Summed loot: chance-toggled items. Rolled once per client seed; k successes -> original + (k-1) copies
[HarmonyPatch(typeof(UT_SpawnChance), nameof(UT_SpawnChance.Check))]
public static class Patch_SeedSplit_SpawnChance {
	private static bool Prefix(UT_SpawnChance __instance) {
		try {
			if (!SeedSplit.Active || !CL_GameManager.IsInGame() || !SeedSplit.IsLootToggle(__instance.gameObject)) return true;
			var rolls = SeedSplit.Instance.Rolls(__instance);
			int hits = 0;
			for (int i = 0; i < rolls.Length; i++)
				if (__instance.spawnSettings.RandomCheck(ref rolls[i])) hits++;
			var go = __instance.gameObject;
			if (hits == 0) {
				go.SetActive(false);
				__instance.onFail.Invoke();
				return false;
			}
			go.SetActive(true);
			__instance.onSuccess.Invoke();
			for (int c = 1; c < hits; c++) {
				var copy = Object.Instantiate(go, go.transform.position + SeedSplit.CopyOffset(c), go.transform.rotation, go.transform.parent);
				copy.name = go.name;
				foreach (var sc in copy.GetComponentsInChildren<UT_SpawnChance>(true)) Object.DestroyImmediate(sc);
				SeedSplit.TagCopy(go, copy, c);
			}
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] SpawnChance: {ex}");
			return true;
		}
	}
}

// Enemy scaling: a chance wrapper that activates a placed enemy adds extra copies.
[HarmonyPatch(typeof(UT_SpawnChance), nameof(UT_SpawnChance.Check))]
public static class Patch_SeedSplit_EnemyChance {
	private static void Postfix(UT_SpawnChance __instance) {
		try {
			if (!SeedSplit.Active || !CL_GameManager.IsInGame()) return;
			var go = __instance.gameObject;
			if (!go.activeSelf || !SeedSplit.IsEnemyToggle(go)) return;
			int extra = SeedSplit.ExtraEnemyCount(__instance);
			for (int i = 1; i <= extra; i++) {
				var copy = Object.Instantiate(go,
					go.transform.position + SeedSplit.CopyOffset(i, 2f),
					go.transform.rotation, go.transform.parent);
				copy.name = go.name;
				foreach (var sc in copy.GetComponentsInChildren<UT_SpawnChance>(true))
					Object.DestroyImmediate(sc);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] enemy chance: {ex}");
		}
	}
}

// Summed loot: spawn-by-id items and crates. One roll per client seed, spawned synchronously and spread apart.
// Enemies (Denizen_* ids) are scaled instead.
[HarmonyPatch(typeof(UT_SpawnEntityByID), nameof(UT_SpawnEntityByID.Spawn))]
public static class Patch_SeedSplit_SpawnEntityByID {
	private static readonly AccessTools.FieldRef<UT_SpawnEntityByID, PcgRandom> RngRef =
		AccessTools.FieldRefAccess<UT_SpawnEntityByID, PcgRandom>("rng");

	private static bool Prefix(UT_SpawnEntityByID __instance) {
		try {
			if (!SeedSplit.Active) return true;
			if (!SeedSplit.IsLootId(__instance.idToSpawn) && SeedSplit.IsEnemyId(__instance.idToSpawn)) {
				int extra = SeedSplit.ExtraEnemyCount(__instance);
				if (extra <= 0) return true;
				var rng = RngRef(__instance);
				bool ok = __instance.spawnSettings.RandomCheck(ref rng);
				RngRef(__instance) = rng;
				if (!ok) return false;
				for (int i = 0; i <= extra; i++) SpawnNow(__instance, i);
				return false;
			}
			if (!SeedSplit.IsLootId(__instance.idToSpawn)) return true;
			var rolls = SeedSplit.Instance.Rolls(__instance);
			int copy = 0;
			for (int i = 0; i < rolls.Length; i++) {
				if (!__instance.spawnSettings.RandomCheck(ref rolls[i])) continue;
				var go = SpawnNow(__instance, copy);
				if (go != null) SeedSplit.TagSpawned(__instance, copy, new[] { go });
				copy++;
			}
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] SpawnEntityByID: {ex}");
			return true;
		}
	}

	internal static GameObject? SpawnNow(UT_SpawnEntityByID s, int copy) {
		GameObject asset = CL_AssetManager.GetAssetGameObject(s.idToSpawn, s.customDatabase);
		if (asset == null) return null;
		Transform parent = s.customParent != null ? s.customParent : s.transform;
		GameObject go = Object.Instantiate(asset, s.transform.position + SeedSplit.CopyOffset(copy), s.transform.rotation, parent);
		if (s.forceKinematicIfRigidbody && go.TryGetComponent<Rigidbody>(out var rb)) rb.isKinematic = true;
		if (go.TryGetComponent<Item_Object>(out var item)) {
			if (s.useCustomEntityData) item.itemData.data = s.entityData;
			item.itemData.respawnLimitFlagID = s.respawnLimitFlagID;
			item.itemData.respawnLimit = s.respawnLimit;
		}
		if (s.saveSpawnedObject && go.TryGetComponent<GameEntity>(out var entity)) entity.canSave = true;
		s.hasSpawned = true;
		return go;
	}
}

// Summed loot: spawn-table spawners with loot tables. Original logic runs once per client seed.
[HarmonyPatch(typeof(UT_SPT_Spawner), nameof(UT_SPT_Spawner.Spawn), new[] { typeof(string) })]
public static class Patch_SeedSplit_SPTSpawner {
	private static readonly AccessTools.FieldRef<UT_SPT_Spawner, PcgRandom> RngRef =
		AccessTools.FieldRefAccess<UT_SPT_Spawner, PcgRandom>("rng");
	[ThreadStatic] private static bool _inner;

	private static bool Prefix(UT_SPT_Spawner __instance, string spawnID) {
		if (_inner) return true;
		try {
			if (!SeedSplit.Active) return true;
			if (!SeedSplit.IsLootTable(__instance.spawnTable) && SeedSplit.IsEnemyTable(__instance.spawnTable)) {
				int extra = SeedSplit.ExtraEnemyCount(__instance);
				if (extra <= 0) return true;
				_inner = true;
				try {
					__instance.Spawn(spawnID);
					for (int i = 0; i < extra; i++) __instance.Spawn(spawnID);
				} finally {
					_inner = false;
				}
				return false;
			}
			if (!SeedSplit.IsLootTable(__instance.spawnTable)) return true;
			var rolls = SeedSplit.Instance.Rolls(__instance);
			if (__instance.spawnLocation == null) __instance.spawnLocation = __instance.transform;
			var loc = __instance.spawnLocation;
			Vector3 home = loc.position;
			bool parentToLevel = __instance.setParentToCurrentLevel;
			var scene = __instance.gameObject.scene;
			_inner = true;
			__instance.setParentToCurrentLevel = false;
			try {
				for (int i = 0; i < rolls.Length; i++) {
					var before = new HashSet<GameObject>(scene.GetRootGameObjects());
					RngRef(__instance) = rolls[i];
					loc.position = home + SeedSplit.CopyOffset(i);
					__instance.Spawn(spawnID);
					rolls[i] = RngRef(__instance);
					var spawned = scene.GetRootGameObjects().Where(g => !before.Contains(g)).ToList();
					SeedSplit.TagSpawned(__instance, i, spawned);
					if (parentToLevel && WorldLoader.initialized && WorldLoader.instance.GetCurrentLevel()?.GetLevel() != null)
						foreach (var g in spawned) g.transform.parent = WorldLoader.instance.GetCurrentLevel().GetLevel().transform;
				}
			} finally {
				loc.position = home;
				__instance.setParentToCurrentLevel = parentToLevel;
				_inner = false;
			}
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] SPT_Spawner: {ex}");
			return true;
		}
	}
}

// Summed loot: proximity spawners of currency roaches / items. Original logic runs once per client seed.
[HarmonyPatch(typeof(UT_TriggerSpawner), nameof(UT_TriggerSpawner.Spawn))]
public static class Patch_SeedSplit_TriggerSpawner {
	private static readonly AccessTools.FieldRef<UT_TriggerSpawner, PcgRandom> RngRef =
		AccessTools.FieldRefAccess<UT_TriggerSpawner, PcgRandom>("rng");
	[ThreadStatic] private static bool _inner;

	private static bool IsLoot(UT_TriggerSpawner s) =>
		s.spawnTable != null ? SeedSplit.IsLootTable(s.spawnTable)
		: s.spawnObjects != null && s.spawnObjects.Count > 0 && s.spawnObjects.All(SeedSplit.IsLootPrefab);

	private static bool IsEnemy(UT_TriggerSpawner s) =>
		s.spawnTable != null ? SeedSplit.IsEnemyTable(s.spawnTable)
		: s.spawnObjects != null && s.spawnObjects.Count > 0 && s.spawnObjects.All(SeedSplit.IsEnemyPrefab);

	private static bool Prefix(UT_TriggerSpawner __instance) {
		if (_inner) return true;
		try {
			if (!SeedSplit.Active) return true;
			if (!IsLoot(__instance) && IsEnemy(__instance)) {
				int extra = SeedSplit.ExtraEnemyCount(__instance);
				if (extra <= 0) return true;
				_inner = true;
				try {
					__instance.Spawn();
					for (int i = 0; i < extra; i++) __instance.Spawn();
				} finally {
					_inner = false;
				}
				return false;
			}
			if (!IsLoot(__instance)) return true;
			var rolls = SeedSplit.Instance.Rolls(__instance);
			_inner = true;
			try {
				var parent = __instance.transform.parent;
				for (int i = 0; i < rolls.Length; i++) {
					int from = parent != null ? parent.childCount : 0;
					RngRef(__instance) = rolls[i];
					__instance.Spawn();
					rolls[i] = RngRef(__instance);
					SeedSplit.TagSpawned(__instance, i, SeedSplit.NewChildren(parent, from));
				}
			} finally {
				_inner = false;
			}
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] TriggerSpawner: {ex}");
			return true;
		}
	}
}

// Enemy scaling: spawners that instantiate an enemy object run their original Spawn extra times.
[HarmonyPatch(typeof(UT_SpawnEntity), nameof(UT_SpawnEntity.Spawn))]
public static class Patch_SeedSplit_SpawnEntity {
	[ThreadStatic] private static bool _inner;

	private static bool Prefix(UT_SpawnEntity __instance) {
		if (_inner) return true;
		try {
			if (!SeedSplit.Active || !CL_GameManager.IsInGame()) return true;
			bool enemy = SeedSplit.IsEnemyPrefab(__instance.spawnObject)
				|| (__instance.randomizeObjects != null
					&& __instance.randomizeObjects.Any(SeedSplit.IsEnemyPrefab));
			if (!enemy) return true;
			int extra = SeedSplit.ExtraEnemyCount(__instance);
			if (extra <= 0) return true;
			_inner = true;
			try {
				__instance.Spawn();
				for (int i = 0; i < extra; i++) __instance.Spawn();
			} finally {
				_inner = false;
			}
			return false;
		} catch (Exception ex) {
			_inner = false;
			MPMain.LogError($"[SeedSplit] SpawnEntity: {ex}");
			return true;
		}
	}
}

[HarmonyPatch(typeof(UT_RadiusSpawner), nameof(UT_RadiusSpawner.Spawn))]
public static class Patch_SeedSplit_RadiusSpawner {
	[ThreadStatic] private static bool _inner;

	private static bool IsEnemy(UT_RadiusSpawner s) =>
		s.spawnTable != null ? SeedSplit.IsEnemyTable(s.spawnTable)
		: s.spawnObjects != null && s.spawnObjects.Count > 0 && s.spawnObjects.All(SeedSplit.IsEnemyPrefab);

	private static bool Prefix(UT_RadiusSpawner __instance) {
		if (_inner) return true;
		try {
			if (!SeedSplit.Active || !CL_GameManager.IsInGame() || !IsEnemy(__instance)) return true;
			int extra = SeedSplit.ExtraEnemyCount(__instance);
			if (extra <= 0) return true;
			_inner = true;
			try {
				__instance.Spawn();
				for (int i = 0; i < extra; i++) __instance.Spawn();
			} finally {
				_inner = false;
			}
			return false;
		} catch (Exception ex) {
			_inner = false;
			MPMain.LogError($"[SeedSplit] RadiusSpawner: {ex}");
			return true;
		}
	}
}

// Vending: a machine broken by one player breaks for everyone. The breaker's own free buys are
// broadcast as dropped items, so the loot comes from the breaker's assortment.
[HarmonyPatch(typeof(ENV_VendingMachine), nameof(ENV_VendingMachine.Kill))]
public static class Patch_SeedSplit_VendorKill {
	private static void Prefix(ENV_VendingMachine __instance) {
		try {
			if (!SeedSplit.Active) return;
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(SeedSplit.KIND_VENDOR_BREAK);
			writer.Put(SeedSplit.VendorKey(__instance));
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] VendorKill: {ex}");
		}
	}
}

// Vending: the stock is personal, but what drops out is a networked item everybody sees
[HarmonyPatch(typeof(ENV_VendingMachine), nameof(ENV_VendingMachine.Buy), new[] { typeof(int), typeof(bool), typeof(bool) })]
public static class Patch_SeedSplit_VendingBuy {
	private static void Prefix(ENV_VendingMachine __instance, out int __state) {
		var parent = __instance.transform.parent;
		__state = parent != null ? parent.childCount : -1;
	}

	private static void Postfix(ENV_VendingMachine __instance, int __state) {
		try {
			if (!SeedSplit.Active || __state < 0) return;
			var parent = __instance.transform.parent;
			var spawned = new List<Item_Object>();
			for (int i = __state; i < parent.childCount; i++) {
				if (!parent.GetChild(i).TryGetComponent<Item_Object>(out var item)) continue;
				// keep it out of scene item registration; it becomes a dropped item owned by the buyer
				var identity = item.GetComponent<NetworkedItem>() ?? item.gameObject.AddComponent<NetworkedItem>();
				identity.itemCreateType = ItemType.DroppedItem;
				spawned.Add(item);
			}
			if (spawned.Count > 0) WorldSyncManager.Instance.StartCoroutine(BroadcastNextFrame(spawned));
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] VendingBuy: {ex}");
		}
	}

	private static IEnumerator BroadcastNextFrame(List<Item_Object> items) {
		yield return null;
		foreach (var item in items)
			if (item != null) DroppedItemModule.Instance.NotifyLocalDrop(item);
	}
}

#endregion

// Roaches are items: catching one already syncs as a scene item pickup. Squishing one is a kill, sync it as removal.
[HarmonyPatch(typeof(DEN_Roach), nameof(DEN_Roach.Kill))]
public static class Patch_SeedSplit_RoachKill {
	private static readonly AccessTools.FieldRef<GameEntity, bool> DeadRef = AccessTools.FieldRefAccess<GameEntity, bool>("dead");

	private static void Prefix(DEN_Roach __instance, out bool __state) => __state = DeadRef(__instance);

	private static void Postfix(DEN_Roach __instance, bool __state) {
		try {
			if (__state || !DeadRef(__instance) || !SeedSplit.Active) return;
			if (__instance.TryGetComponent<NetworkedItem>(out var identity) && identity.itemCreateType == ItemType.SceneItem && identity.networkId != 0)
				SceneItemModule.Instance.NotifyLocalRemove(identity);
			else
				SeedSplit.OnRoachKilled(__instance);
		} catch (Exception ex) {
			MPMain.LogError($"[SeedSplit] RoachKill: {ex}");
		}
	}
}
