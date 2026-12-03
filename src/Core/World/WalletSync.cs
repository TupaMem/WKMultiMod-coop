using HarmonyLib;
using Steamworks;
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
using static WKMPMod.UI.UI_Manager;

namespace WKMPMod.World;

/// <summary>
/// Team run wallets and host facility upgrades.
/// <para>
/// Team mode (<see cref="CoopTeams"/>): teammates share one run wallet. The host owns every team wallet: a client
/// never changes its own copy, it sends spends and gains as deltas, the host applies them and broadcasts all team
/// values, and each client mirrors its team's value. A player without a team, every player in solo mode, and
/// unlimited roaches keep the vanilla personal wallet. Starting roaches still come from each player's own bank and
/// go into the team wallet. At the end of the run each member banks an even share of the team wallet.
/// </para>
/// <para>
/// Facility upgrades are read from the host's save: the host publishes the owned (facility, upgrade) pairs, and a
/// client's <see cref="FacilityUpgrade.IsOwned"/> answers from that set instead of its own save. Clients cannot buy
/// upgrades. Iron Knuckle keeps the vanilla rules.
/// </para>
/// </summary>
public class WalletSync : Singleton<WalletSync>, ISyncModule {
	// Packet kinds on the WorldStateSync channel (see MassSync.HandlePacket).
	public const byte KIND_DELTA = 10;     // client -> host: int delta (applied to the sender's team)
	public const byte KIND_STATE = 11;     // host -> all: byte count, (string key, int value)
	public const byte KIND_UPGRADES = 12;  // host -> all: ushort count, (facility, upgrade) strings
	public const byte KIND_UPGRADE = 13;   // host -> all: facility, upgrade

	private const float CHANGE_INTERVAL = 0.2f;
	private const float HEARTBEAT_INTERVAL = 2f;
	private const float UPGRADE_INTERVAL = 10f;
	private const int WALLET_MAX = 999;

	private readonly TickTimer _changeTick = new TickTimer(CHANGE_INTERVAL, true, staggered: true);
	private readonly TickTimer _heartbeatTick = new TickTimer(HEARTBEAT_INTERVAL, true, staggered: true);
	private readonly TickTimer _upgradeTick = new TickTimer(UPGRADE_INTERVAL, true, staggered: true);

	// team key -> value; owned by the host, mirrored by clients (so a migrated host knows every team)
	private readonly Dictionary<string, int> _teams = new();
	private bool _dirty;

	private readonly Dictionary<string, HashSet<string>> _hostUpgrades = new();
	private bool _hasHostSet;

	public string ModuleName => "WalletSync";
	public bool IsEnabled { get; set; } = true;

	private WalletSync() {
		EventBusNet.OnLobbyMemberJoined += _ => SendUpgradesSafe();
		EventBusNet.OnPlayerConnected += _ => SendUpgradesSafe();
		EventBusNet.OnLobbyHostChanged += (_, isHost) => {
			if (!isHost) return;
			// the upgrades stay from the old host for the rest of the run; the team wallets continue from the mirror
			_dirty = true;
			SendUpgradesSafe();
		};
	}

	#region[State]

	/// <summary>Unlimited roaches make the wallet meaningless; keep the vanilla local behaviour.</summary>
	public static bool Unlimited {
		get {
			try {
				return CL_GameManager.gMan != null
					&& CL_GameManager.GetBaseGamemode() != null
					&& CL_GameManager.GetBaseGamemode().HasActiveSetting("unlimited");
			} catch {
				return false;
			}
		}
	}

	private static bool InRun {
		get {
			try {
				return CL_GameManager.gMan != null && CL_GameManager.GetBaseGamemode() != null;
			} catch {
				return false;
			}
		}
	}

	/// <summary>The local player's run wallet is a team wallet owned by the host.</summary>
	public static bool LocalInTeam =>
		MPCore.IsInLobby && InRun && !Unlimited && CoopTeams.HasTeam(MPSteamworks.UserSteamId);

	public static bool HasHostSet => Instance._hasHostSet;

	/// <summary>
	/// Owned upgrades come from the published host set: clients always, and a client that became
	/// host after a migration (its own save was never the source of the run upgrades).
	/// </summary>
	public static bool UseHostUpgradeSet {
		get {
			try {
				return MPCore.IsInLobby && CL_GameManager.gMan != null && !Unlimited
					&& Instance._hasHostSet && !CL_GameManager.IsIronKnuckle();
			} catch {
				return false;
			}
		}
	}

	public static bool HostOwns(string facilityID, string upgradeID) {
		try {
			if (string.IsNullOrEmpty(facilityID) || string.IsNullOrEmpty(upgradeID)) return false;
			return Instance._hostUpgrades.TryGetValue(facilityID, out var set) && set.Contains(upgradeID);
		} catch {
			return false;
		}
	}

	#endregion

	#region[Lifecycle]

	public void SyncUpdate(float deltaTime) {
		if (!MPCore.CanSync || !MPSteamworks.IsHost) return;
		if (_upgradeTick.TryTick()) SendUpgrades();
		if (Unlimited || !InRun) return;
		if ((_dirty && _changeTick.TryTick()) || _heartbeatTick.TryTick()) {
			_dirty = false;
			SendState();
		}
	}

	public void OnResetMap() {
		// the wallets and the host upgrades survive level loads inside a run; resend both after the load
		_dirty = true;
		SendUpgradesSafe();
	}

	public void OnLeave() => ResetRun();

	public void OnEnd() => ResetRun();

	private void ResetRun() {
		_hostUpgrades.Clear();
		_hasHostSet = false;
		_teams.Clear();
		_dirty = false;
	}

	/// <summary>A new run starts: every team wallet starts empty.</summary>
	public static void ResetWallets() {
		try {
			Instance._teams.Clear();
			Instance._dirty = true;
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] reset wallets: {ex}");
		}
	}

	#endregion

	#region[Team wallets]

	private int TeamValue(string key) => _teams.TryGetValue(key, out int v) ? v : 0;

	/// <summary>Host: applies a delta to a team wallet; keeps the host's own copy in sync.</summary>
	private void HostApply(string key, int delta) {
		int value = Mathf.Clamp(TeamValue(key) + delta, 0, WALLET_MAX);
		_teams[key] = value;
		_dirty = true;
		if (LocalInTeam && CoopTeams.KeyOf(MPSteamworks.UserSteamId) == key) CL_GameManager.SetRoaches(value);
	}

	/// <summary>Local spend or gain while in a team wallet. Returns false to run the vanilla personal wallet.</summary>
	internal bool TryRouteLocal(int delta) {
		if (!LocalInTeam || delta == 0 || !MPCore.IsInLobby) return false;
		string key = CoopTeams.KeyOf(MPSteamworks.UserSteamId);
		if (MPSteamworks.IsHost) {
			HostApply(key, delta);
			return true;
		}
		if (!MPCore.CanSync) return false;
		SendDelta(delta);
		return true;
	}

	/// <summary>
	/// End of the local player's run: bank an even share of the team wallet. Teammates may still be playing, so the
	/// share is split between the members that have not left the run yet, and it is taken out of the team wallet.
	/// </summary>
	internal void PrepareBank() {
		if (!LocalInTeam) return;
		ulong self = MPSteamworks.UserSteamId;
		string key = CoopTeams.KeyOf(self);
		int total = _teams.TryGetValue(key, out int v) ? v : CL_GameManager.GetRoaches();
		var holders = CoopTeams.MembersOf(key).Where(id => id == self || !GhostSync.IsOutOfRun(id)).ToList();
		int index = holders.IndexOf(self);
		int share = holders.Count == 0 ? total : total / holders.Count + (index >= 0 && index < total % holders.Count ? 1 : 0);
		// shortcut: two teammates ending within one wallet broadcast may under-bank the remainder; fine for play
		TryRouteLocal(-share);
		CL_GameManager.SetRoaches(share);
		MPMain.LogInfo($"[WalletSync] banking share {share} of team wallet {total} ({holders.Count} holders)");
	}

	#endregion

	#region[Network]

	public void HandlePacket(IDType senderId, byte kind, DataReader reader) {
		try {
			if (kind == KIND_DELTA) {
				if (!MPSteamworks.IsHost || senderId == MPSteamworks.UserSteamId) return;
				if (!MPSteamworks.Instance.MemberIDs.Contains(senderId)) return;
				int delta = reader.GetInt();
				if (delta == 0 || !CoopTeams.HasTeam(senderId)) return;
				HostApply(CoopTeams.KeyOf(senderId), delta);
				return;
			}

			if (kind == KIND_STATE) {
				if (MPSteamworks.IsHost || senderId != MPSteamworks.Instance.HostSteamId) return;
				byte count = reader.GetByte();
				_teams.Clear();
				for (int i = 0; i < count; i++) _teams[reader.GetString()] = reader.GetInt();
				if (LocalInTeam) CL_GameManager.SetRoaches(TeamValue(CoopTeams.KeyOf(MPSteamworks.UserSteamId)));
				return;
			}

			if (kind == KIND_UPGRADES) {
				if (MPSteamworks.IsHost || senderId != MPSteamworks.Instance.HostSteamId) return;
				ushort count = reader.GetUShort();
				_hostUpgrades.Clear();
				for (int i = 0; i < count; i++) {
					AddHostUpgrade(reader.GetString(), reader.GetString());
				}
				_hasHostSet = true;
				RefreshFacilities();
				return;
			}

			if (kind == KIND_UPGRADE) {
				if (MPSteamworks.IsHost || senderId != MPSteamworks.Instance.HostSteamId) return;
				AddHostUpgrade(reader.GetString(), reader.GetString());
				_hasHostSet = true;
				RefreshFacilities();
			}
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] packet {kind}: {ex}");
		}
	}

	// shortcut: spends are fire-and-forget deltas; two teammates can overdraw the wallet inside one broadcast
	// window and the host clamps at 0. Add a reservation/ack protocol if this shows up in play.
	private void SendDelta(int delta) {
		try {
			var writer = GetWriter(MPSteamworks.UserSteamId, MPSteamworks.Instance.HostSteamId, PacketType.WorldStateSync);
			writer.Put(KIND_DELTA);
			writer.Put(delta);
			MPSteamworks.Instance.SendToHost(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] send delta: {ex}");
		}
	}

	private void SendState() {
		try {
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_STATE);
			var pairs = _teams.Take(255).ToList();
			writer.Put((byte)pairs.Count);
			foreach (var (key, value) in pairs) {
				writer.Put(key);
				writer.Put(value);
			}
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] send state: {ex}");
		}
	}

	internal void SendUpgrade(string facilityID, string upgradeID) {
		try {
			if (!MPCore.CanSync || !MPSteamworks.IsHost) return;
			if (string.IsNullOrEmpty(facilityID) || string.IsNullOrEmpty(upgradeID)) return;
			// a migrated host answers its own IsOwned from _hostUpgrades, so keep the set current
			AddHostUpgrade(facilityID, upgradeID);
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_UPGRADE);
			writer.Put(facilityID);
			writer.Put(upgradeID);
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] send upgrade: {ex}");
		}
	}

	private static void SendUpgradesSafe() {
		try {
			if (MPSteamworks.IsHost) Instance.SendUpgrades();
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] send upgrades: {ex}");
		}
	}

	private void SendUpgrades() {
		try {
			if (!MPCore.CanSync || !MPSteamworks.IsHost) return;
			// after host migration the published set belongs to the old host and must not be replaced
			var pairs = _hasHostSet ? HostPairs() : OwnedUpgrades();
			var writer = GetWriter(MPSteamworks.UserSteamId, MPProtocol.BroadcastId, PacketType.WorldStateSync);
			writer.Put(KIND_UPGRADES);
			writer.Put((ushort)Math.Min(pairs.Count, ushort.MaxValue));
			int sent = 0;
			foreach (var (facilityID, upgradeID) in pairs) {
				if (sent++ >= ushort.MaxValue) break;
				writer.Put(facilityID);
				writer.Put(upgradeID);
			}
			MPSteamworks.Instance.Broadcast(writer, SendType.Reliable);
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] send upgrades: {ex}");
		}
	}

	private List<(string facilityID, string upgradeID)> HostPairs() {
		var pairs = new List<(string, string)>();
		foreach (var kv in _hostUpgrades) {
			foreach (var upgradeID in kv.Value) pairs.Add((kv.Key, upgradeID));
		}
		return pairs;
	}

	private static List<(string facilityID, string upgradeID)> OwnedUpgrades() {
		var pairs = new List<(string, string)>();
		try {
			var save = StatManager.saveData;
			if (save?.facilities == null) return pairs;
			foreach (var facility in save.facilities) {
				if (facility?.upgrades == null) continue;
				foreach (var upgrade in facility.upgrades) {
					if (upgrade != null && upgrade.owned) pairs.Add((facility.id, upgrade.id));
				}
			}
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] collect upgrades: {ex}");
		}
		return pairs;
	}

	private void AddHostUpgrade(string facilityID, string upgradeID) {
		if (string.IsNullOrEmpty(facilityID) || string.IsNullOrEmpty(upgradeID)) return;
		if (!_hostUpgrades.TryGetValue(facilityID, out var set)) {
			set = new HashSet<string>();
			_hostUpgrades[facilityID] = set;
		}
		set.Add(upgradeID);
	}

	private static void RefreshFacilities() {
		try {
			Facility.onPurchaseUpgrade?.Invoke();
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] refresh facilities: {ex}");
		}
	}

	#endregion
}

[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.AddRoaches))]
public static class Patch_WalletSync_AddRoaches {
	private static bool Prefix(int i, bool global) {
		try {
			if (global) return true;
			return !WalletSync.Instance.TryRouteLocal(i);
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] add roaches: {ex}");
			return true;
		}
	}
}

[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.WithdrawRoachesFromGlobalBank))]
public static class Patch_WalletSync_Withdraw {
	private static bool Prefix(int i, ref int __result) {
		try {
			if (!WalletSync.LocalInTeam || WalletSync.Unlimited) return true;
			int amount = Mathf.Min(CL_GameManager.GetRoaches(global: true), i);
			if (!WalletSync.Instance.TryRouteLocal(amount)) return true;
			CL_GameManager.SetRoaches(CL_GameManager.GetRoaches(global: true) - amount, global: true);
			__result = amount;
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] withdraw: {ex}");
			return true;
		}
	}
}

[HarmonyPatch(typeof(CL_GameManager), nameof(CL_GameManager.MoveRunRoachesIntoBank))]
public static class Patch_WalletSync_BankRun {
	private static void Prefix() {
		try {
			// every team member banks an even share of the team wallet
			WalletSync.Instance.PrepareBank();
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] bank: {ex}");
		}
	}
}

[HarmonyPatch(typeof(FacilityUpgrade), nameof(FacilityUpgrade.IsOwned))]
public static class Patch_WalletSync_IsOwned {
	private static bool Prefix(FacilityUpgrade __instance, string facilityID, ref bool __result) {
		try {
			if (!WalletSync.UseHostUpgradeSet) return true;
			__result = WalletSync.HostOwns(facilityID, __instance.id);
			return false;
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] is owned: {ex}");
			return true;
		}
	}
}

[HarmonyPatch(typeof(FacilityUpgrade), nameof(FacilityUpgrade.Purchase),
	new Type[] { typeof(StatManager.SaveData.Facility) })]
public static class Patch_WalletSync_Purchase {
	private static bool Prefix() {
		try {
			if (!MPCore.IsInLobby || MPSteamworks.IsHost || CL_GameManager.gMan == null) return true;
			MPCore.SystemMessage("Only the host can buy upgrades.", UIDisplayType.TipHeader, 4f);
			return false;
		} catch {
			return true;
		}
	}

	private static void Postfix(FacilityUpgrade __instance, StatManager.SaveData.Facility facility) {
		try {
			if (facility != null && MPSteamworks.IsHost) {
				WalletSync.Instance.SendUpgrade(facility.id, __instance.id);
			}
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] purchase postfix: {ex}");
		}
	}
}

[HarmonyPatch(typeof(App_Facility_Card), nameof(App_Facility_Card.PurchaseUpgrade))]
public static class Patch_WalletSync_CardPurchase {
	private static bool Prefix() {
		try {
			if (!MPCore.IsInLobby || MPSteamworks.IsHost || CL_GameManager.gMan == null) return true;
			MPCore.SystemMessage("Only the host can buy upgrades.", UIDisplayType.TipHeader, 4f);
			return false;
		} catch {
			return true;
		}
	}
}

[HarmonyPatch(typeof(App_Facility_Card), nameof(App_Facility_Card.CheckLock))]
public static class Patch_WalletSync_CardLock {
	private static readonly AccessTools.FieldRef<App_Facility_Card, FacilityUpgrade> CardUpgrade =
		AccessTools.FieldRefAccess<App_Facility_Card, FacilityUpgrade>("upgrade");
	private static readonly AccessTools.FieldRef<App_Facility_Card, StatManager.SaveData.Facility> CardFacility =
		AccessTools.FieldRefAccess<App_Facility_Card, StatManager.SaveData.Facility>("facility");

	private static void Postfix(App_Facility_Card __instance) {
		try {
			if (!WalletSync.UseHostUpgradeSet) return;
			var upgrade = CardUpgrade(__instance);
			var facility = CardFacility(__instance);
			if (upgrade != null && facility != null && __instance.purchasedObject != null) {
				__instance.purchasedObject.SetActive(upgrade.IsOwned(facility.id));
			}
		} catch (Exception ex) {
			MPMain.LogError($"[WalletSync] card lock: {ex}");
		}
	}
}

[HarmonyPatch(typeof(StatManager.SaveData.Facility), nameof(StatManager.SaveData.Facility.HasUpgrade))]
public static class Patch_WalletSync_StartTier {
	private static bool Prefix(StatManager.SaveData.Facility __instance, string upgradeId, ref bool __result) {
		try {
			if (!WalletSync.UseHostUpgradeSet) return true;
			if (upgradeId == null || !upgradeId.StartsWith("UPG_Global_StartingRoaches_", StringComparison.Ordinal)) return true;
			__result = WalletSync.HostOwns(__instance.id, upgradeId);
			return false;
		} catch {
			return true;
		}
	}
}
