using Iridium.Config;
using ADOFAI;
using HarmonyLib;
using Iridium;
using UnityEngine;

namespace Iridium.Patches.UI
{
	[HarmonyPatch(typeof(scrUIController), "Update")]
	[IriPatch(Path = "ui/autoplayText", Pre = typeof(UISettings), Condition = "moveAutoplayText")]
	public static class AutoplayTextPositionPatch
	{
		private static bool _isAutoplayModified = false;
		private static Vector3 _originalAutoplayPos;
		private static Transform? _modifiedTransform;

		[HarmonyPrefix]
		public static void Prefix()
		{
			RefreshAutoplayTextPosition();
		}

		public static void RefreshAutoplayTextPosition()
		{
			if (scrUIController.instance?.txtDebug == null) return;
			var transform = scrUIController.instance.txtDebug.transform;
			if (_isAutoplayModified && !ReferenceEquals(_modifiedTransform, transform))
			{
				// A level reload can replace txtDebug. Do not apply the old object's
				// saved position to the new UI object.
				_isAutoplayModified = false;
				_modifiedTransform = null;
			}
			if (!Main.Settings.ui.moveAutoplayText)
			{
				RestoreAutoplayTextPosition();
				return;
			}

			if (!_isAutoplayModified)
			{
				_originalAutoplayPos = transform.localPosition;
				_modifiedTransform = transform;
				_isAutoplayModified = true;
			}

			transform.localPosition = new Vector3(Main.Settings.ui.autoplayTextX, Main.Settings.ui.autoplayTextY, 0f);
		}

		public static void RestoreAutoplayTextPosition()
		{
			if (!_isAutoplayModified || _modifiedTransform == null) return;
			_modifiedTransform.localPosition = _originalAutoplayPos;
			_isAutoplayModified = false;
			_modifiedTransform = null;
		}
	}
}
