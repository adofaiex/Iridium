using Iridium.Config;
using ADOFAI;
using HarmonyLib;

namespace Iridium.Patches.UI
{
	[HarmonyPatch(typeof(scnGame), nameof(scnGame.Play))]
	[IriPatch(Path = "ui/countdown", Pre = typeof(UISettings), Condition = "alwaysCountdown")]
	public static class AlwaysCountdownPatch
	{
		private static bool _tempAuto;
		private static bool _restorePending;

		public static void Prefix()
		{
			if (!Main.Settings.ui.alwaysCountdown || !ADOBase.isLevelEditor) return;
			_tempAuto = RDC.auto;
			_restorePending = true;
			RDC.auto = false;
		}

		public static void Postfix()
		{
			RestoreAuto();
		}

		public static System.Exception? Finalizer(System.Exception? __exception)
		{
			RestoreAuto();
			return __exception;
		}

		private static void RestoreAuto()
		{
			if (!_restorePending) return;
			RDC.auto = _tempAuto;
			_restorePending = false;
		}
	}
}
