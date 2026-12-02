using DG.Tweening.Plugins.Core;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Text;
using WKMPMod.Core;
using WKMPMod.Data;
using WKMPMod.Util;
using WKMPMod.World;
using static Damageable;

namespace WKMPMod.Patch;

[HarmonyPatch(typeof(CL_GameManager))]
public class Patch_CL_GameManager {
	// 累计的 TP 带来的高度跳变
	public static float HeightOffset = 0f;

	[HarmonyPatch(nameof(CL_GameManager.GetPlayerTravelDistance))]
	[HarmonyPostfix]
	public static void GetDistance(ref float __result) {
		// 在原始计算结果基础上, 减去偏移量
		__result -= HeightOffset;
	}

	[HarmonyPatch(nameof(CL_GameManager.GetPlayerCorrectedHeight))]
	[HarmonyPostfix]
	public static void GetHeight(ref float __result) {
		__result -= HeightOffset;
	}

	[HarmonyPatch(nameof(CL_GameManager.Win))]
	[HarmonyPrefix]
	public static void Win() {
		EventBusGame.NotifyPlayerWin();
	}

	// 死亡信息总线调用; 返回 false 时玩家以幽灵状态留在本局, 跳过原版死亡/结束流程
	[HarmonyPatch(nameof(CL_GameManager.Die))]
	[HarmonyPrefix]
	public static bool Die(string type) {
		bool ghost = false;
		try {
			// 幽灵判定必须先于死亡广播: 掉落清单按“复活后仍保留”过滤
			var local = ENT_Player.GetPlayer();
			if (local != null && !GhostSync.Instance.HandleLocalDeath(type, local)) ghost = true;
		} catch (Exception ex) {
			MPMain.LogError($"[GhostSync] death decision: {ex}");
		}
		try {
			// 死亡切换发生前通知总线
			if (MPCore.IsInLobby && !CL_GameManager.gMan.IsReviving()) {
				EventBusGame.NotifyPlayerDeath(type, Patch_ENT_Player.killDamageInfo);
				MPMain.LogInfo(Localization.GetLog("Patch.PlayerDeath", type));
				Patch_ENT_Player.killDamageInfo = null;
			}
		} catch (Exception ex) {
			MPMain.LogError($"[{ex.GetType().Name}] {ex.Message}\n{ex.StackTrace}");
		}
		return !ghost;
	}

	public static void RestartHeightOffset() {
		HeightOffset = 0f;
	}

	#region[记录生成标记]	

	[HarmonyPatch(nameof(CL_GameManager.HasActiveFlag))]
	[HarmonyPrefix]
	private static bool Patch_HasActiveFlag_Prefix(string name, ref bool __result) {
		if (!MapSync.TryHostFlag(name, out bool value)) return true;
		__result = value;
		return false;
	}

	[HarmonyPatch(nameof(CL_GameManager.HasActiveFlag))]
	[HarmonyPostfix]
	private static void Patch_HasActiveFlag_Postfix(string name, bool __result) => MapSync.RecordFlag(name, __result);

	#endregion
}
