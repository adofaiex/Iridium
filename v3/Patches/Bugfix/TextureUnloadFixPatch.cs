using ADOFAI;
using HarmonyLib;
using Iridium.Config;

namespace Iridium.Patches.Bugfix
{
    [IriPatch(Path = "bugfix/textureUnload", Pre = typeof(MemorySettings), Condition = "fixTextureUnload")]
    [HarmonyPatch(typeof(scnGame), nameof(scnGame.ReloadAssets))]
    public static class TextureUnloadFixPatch
    {
        private static readonly AccessTools.FieldRef<scnGame, TextureManager> _imgHolderRef = 
            AccessTools.FieldRefAccess<scnGame, TextureManager>("imgHolder");

        [HarmonyPrefix]
        public static void Prefix(scnGame __instance, bool reloadDecorations)
        {
            if (!Main.Settings.memory.fixTextureUnload) return;
            if (ADOBase.isLevelEditor) return;
            if (__instance == null) return;
            
            var holder = _imgHolderRef(__instance);
            if (holder != null) holder.MarkAllUnused();
        }
    }
}
