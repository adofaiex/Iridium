using ADOFAI;
using HarmonyLib;
using Iridium.Config;
using Iridium.UI;

namespace Iridium.Patches.Bugfix
{
    [IriPatch(Path = "bugfix/textureUnload", Pre = typeof(MemorySettings), Condition = "fixTextureUnload")]
    public static class TextureUnloadFixPatch
    {
        private static readonly AccessTools.FieldRef<scnGame, TextureManager> _imgHolderRef = 
            AccessTools.FieldRefAccess<scnGame, TextureManager>("imgHolder");

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyPrefix]
        public static void Prefix(scnGame __instance)
        {
            if (!Main.Settings.memory.fixTextureUnload) return;
            if (ADOBase.isLevelEditor || __instance == null) return;
            
            // 在加载新谱面前，标记所有未使用的旧纹理
            var holder = _imgHolderRef(__instance);
            holder?.MarkAllUnused();
        }

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyPostfix]
        public static void Postfix(scnGame __instance)
        {
            if (!Main.Settings.memory.fixTextureUnload) return;
            if (ADOBase.isLevelEditor || __instance == null) return;
            
            // 加载完成后，此时新纹理已被设为 inUse=true，清理旧的
            var holder = _imgHolderRef(__instance);
            holder?.Unload(true);
        }
    }

    // 绝对不能带 fixTextureUnload 条件，否则关闭后它自己也被卸载，就无法再次监听了
    [IriPatch(Path = "bugfix/textureUnloadMonitor", AlwaysOn = true)]
    public static class FixUiTogglePatch
    {
        private static bool _prevState = true;

        [HarmonyPatch(typeof(ImlWindow), "OnGUI")]
        [HarmonyPostfix]
        public static void Postfix()
        {
            if (_prevState != Main.Settings.memory.fixTextureUnload)
            {
                _prevState = Main.Settings.memory.fixTextureUnload;
                PatchManager.UpdateAllPatches();
            }
        }
    }
}
