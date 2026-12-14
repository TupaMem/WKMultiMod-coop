using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using WKMPMod.Util;
using WKMPMod.Core;
using WKMPMod.NetWork;

namespace WKMPMod.World;

/// <summary>
/// Co-op wallet teams, chosen in the lobby (separate from the PvP team rules of the mod).
/// <para>
/// Lobby mode <c>teams</c>: players pick a team (1..4) or none in the lobby. Teammates share one roach wallet and the
/// revive price counts the team's deaths; at the end of the run the wallet is split evenly between the team members.
/// A player without a team keeps a personal wallet. Lobby mode <c>solo</c>: every player keeps a personal wallet.
/// </para>
/// </summary>
public static class CoopTeams {
	public const string LOBBY_MODE = "coop mode";      // "teams" | "solo"
	public const string MEMBER_TEAM = "coop team";     // "1".."4" | "none"; unset = "1"
	public const string MODE_TEAMS = "teams";
	public const string MODE_SOLO = "solo";
	public const string NO_TEAM = "none";
	public const int MAX_TEAMS = 4;

	public static bool TeamMode {
		get {
			try {
				if (!MPCore.IsInLobby) return false;
				var data = MPSteamworks.Instance?.LobbyData;
				return data == null || !data.TryGetValue(LOBBY_MODE, out var mode) || mode != MODE_SOLO;
			} catch {
				return false;
			}
		}
	}

	/// <summary>The player's team id ("1".."4"), or "" without a team or in solo mode.</summary>
	public static string TeamOf(ulong id) {
		if (!TeamMode) return "";
		string raw;
		try {
			raw = MPSteamworks.Instance.GetMemberData(id, MEMBER_TEAM);
		} catch {
			raw = "";
		}
		if (string.IsNullOrEmpty(raw)) return "1";
		return raw == NO_TEAM ? "" : raw;
	}

	public static bool HasTeam(ulong id) => TeamOf(id) != "";

	/// <summary>Wallet / death-counter key: the team, or the player alone.</summary>
	public static string KeyOf(ulong id) {
		string team = TeamOf(id);
		return team != "" ? "team:" + team : "solo:" + id;
	}

	/// <summary>Lobby members sharing this key, sorted by id.</summary>
	public static List<ulong> MembersOf(string key) {
		var members = MPSteamworks.Instance?.MemberIDs;
		if (members == null) return new List<ulong>();
		return members.Where(id => KeyOf(id) == key).OrderBy(id => id).ToList();
	}

	public static void SetMode(bool teams) {
		if (!MPSteamworks.IsHost) return;
		MPSteamworks.Instance.SetLobbyData(LOBBY_MODE, teams ? MODE_TEAMS : MODE_SOLO);
	}

	/// <summary>Lobby button: none -> 1 -> 2 -> 3 -> 4 -> none.</summary>
	public static void CycleOwnTeam() {
		string team = TeamOf(MPSteamworks.UserSteamId);
		int n = int.TryParse(team, out int t) ? t : 0;
		n = (n + 1) % (MAX_TEAMS + 1);
		MPSteamworks.Instance.SetMemberData(MEMBER_TEAM, n == 0 ? NO_TEAM : n.ToString());
	}

	// team colours; red and green are left out, the lobby cards use them for not ready / ready
	private static readonly Color[] _colors = {
		new Color(0.36f, 0.61f, 1f),    // 1 blue
		new Color(1f, 0.84f, 0.25f),    // 2 yellow
		new Color(0.75f, 0.48f, 1f),    // 3 purple
		new Color(0.25f, 0.88f, 0.82f), // 4 cyan
	};

	/// <summary>The team's colour; white without a team.</summary>
	public static Color ColorOf(string team) =>
		int.TryParse(team, out int n) && n >= 1 && n <= _colors.Length ? _colors[n - 1] : Color.white;

	/// <summary>The team's colour name for labels ("BLUE"), or the id for an unknown team.</summary>
	public static string ColorName(string team) =>
		int.TryParse(team, out int n) && n >= 1 && n <= _colors.Length ? Localization.Get("LobbySync.TeamColor" + n) : team;

	public static string Label(ulong id) {
		string team = TeamOf(id);
		return team == "" ? "" : team;
	}
}
