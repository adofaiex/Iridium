using ADOFAI;
using HarmonyLib;
using Iridium.Config;

namespace Iridium.Patches.Bugfix
{
    [IriPatch(Path = "bugfix/textureUnload", Pre = typeof(MemorySettings), Condition = "fixTextureUnload")]
    public static class TextureUnloadFixPatch
    {
        private static readonly AccessTools.FieldRef<scnGame, TextureManager> _imgHolderRef = 
            AccessTools.FieldRefAccess<scnGame, TextureManager>("imgHolder");

        private static bool _isLoadingLevel;

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyPrefix]
        public static void LoadPrefix()
        {
            if (!Main.Settings.memory.fixTextureUnload) return;
            if (ADOBase.isLevelEditor) return;
            _isLoadingLevel = true;
        }

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyPostfix]
        [HarmonyFinalizer]
        public static void LoadPostfix()
        {
            _isLoadingLevel = false;
        }

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.ReloadAssets))]
        [HarmonyPrefix]
        public static void ReloadPrefix(scnGame __instance)
        {
            if (!Main.Settings.memory.fixTextureUnload) return;
            if (ADOBase.isLevelEditor) return;
            if (!_isLoadingLevel) return; 
            
            var holder = _imgHolderRef(__instance);
            if (holder != null) holder.MarkAllUnused();
        }
    }
}
