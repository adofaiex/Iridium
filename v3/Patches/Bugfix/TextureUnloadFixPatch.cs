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

        private static int _loadDepth = 0;

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyPrefix]
        public static void LoadPrefix() => _loadDepth++;

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.LoadAndPlayLevel))]
        [HarmonyFinalizer]
        public static void LoadFinalizer() => _loadDepth = System.Math.Max(0, _loadDepth - 1);

        [HarmonyPatch(typeof(scnGame), nameof(scnGame.ReloadAssets))]
        [HarmonyPrefix]
        public static void ReloadPrefix(scnGame __instance)
        {
            if (_loadDepth <= 0 || __instance == null) return;
            _imgHolderRef(__instance)?.MarkAllUnused();
        }
    }

    [IriPatch(Path = "bugfix/textureUnload", Pre = typeof(MemorySettings), Condition = "fixTextureUnload")]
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
