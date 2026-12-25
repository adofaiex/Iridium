using System;
using ADOFAI;
using HarmonyLib;
using Iridium;
using Iridium.UI;
using UnityEngine;

namespace Iridium.Patches.UI
{
	[HarmonyPatch(typeof(scnEditor), "LateUpdate")]
	[IriPatch(Path = "ui/autoplayHint", AlwaysOn = true)]
	public static class AutoplayHintUIPatch
	{
		private static string? _cachedTemplate;
		private static bool _cachedPaused;
		private static int _cachedKeyCode;
		private static string? _cachedModLang;
		private static SystemLanguage _cachedGameLang;
		private static string? _cachedResult;

		[HarmonyPostfix]
		public static void Postfix(scnEditor __instance)
		{
			if (__instance == null) return;
			var controlsTip = __instance.controlsTip;
			if (controlsTip == null) return;
			if (!RDC.auto || !__instance.playMode) return;

			string targetText;
			if (!Main.Settings.ui.showAutoplayHintUI)
			{
				targetText = "";
			}
			else if (Main.Settings.ui.customAutoplayHint)
			{
				string template = Main.Settings.ui.autoplayHintTemplate;
				if (string.IsNullOrEmpty(template))
				{
					targetText = "";
				}
				else
				{
					bool paused = __instance.pausedInPlayMode;
					int keyCode = Main.Settings.compatibility.editorPauseAllowed && Main.Settings.compatibility.editorPauseEnabled
						? Main.Settings.compatibility.editorPauseKey
						: 32;
					string modLang = Main.Settings.language;
					var gameLang = RDString.language;
					if (_cachedResult == null
						|| _cachedPaused != paused
						|| _cachedKeyCode != keyCode
						|| _cachedGameLang != gameLang
						|| !string.Equals(_cachedTemplate, template, StringComparison.Ordinal)
						|| !string.Equals(_cachedModLang, modLang, StringComparison.Ordinal))
					{
						_cachedTemplate = template;
						_cachedPaused = paused;
						_cachedKeyCode = keyCode;
						_cachedModLang = modLang;
						_cachedGameLang = gameLang;
						_cachedResult = ProcessAutoplayHintTemplate(template, paused, keyCode);
					}
					targetText = _cachedResult;
				}
			}
			else
			{
				return;
			}

			if (!string.Equals(controlsTip.text, targetText, StringComparison.Ordinal))
				controlsTip.text = targetText;
		}

		private static string ProcessAutoplayHintTemplate(string template, bool paused, int keyCode)
		{
			var autoplayText = RDString.Get("status.autoplay");
			var statusText = paused ? RDString.Get("status.paused") : Localization.Get("AutoplayStatusEnabled");
			var keyName = GetKeyDisplayName(keyCode);
			return template
				.Replace("{autoplay}", autoplayText)
				.Replace("{status}", statusText)
				.Replace("{key}", keyName);
		}

		private static string GetKeyDisplayName(int keyCode)
		{
			switch ((KeyCode)keyCode)
			{
				case KeyCode.Space: return "Space";
				case KeyCode.Return: return "Enter";
				case KeyCode.Escape: return "Esc";
				case KeyCode.Tab: return "Tab";
				case KeyCode.LeftShift: return "L-Shift";
				case KeyCode.RightShift: return "R-Shift";
				case KeyCode.LeftControl: return "L-Ctrl";
				case KeyCode.RightControl: return "R-Ctrl";
				case KeyCode.LeftAlt: return "L-Alt";
				case KeyCode.RightAlt: return "R-Alt";
				default:
					if (keyCode >= (int)KeyCode.A && keyCode <= (int)KeyCode.Z)
						return ((char)('A' + (keyCode - (int)KeyCode.A))).ToString();
					if (keyCode >= (int)KeyCode.Alpha0 && keyCode <= (int)KeyCode.Alpha9)
						return ((char)('0' + (keyCode - (int)KeyCode.Alpha0))).ToString();
					if (keyCode >= (int)KeyCode.F1 && keyCode <= (int)KeyCode.F12)
						return "F" + (keyCode - (int)KeyCode.F1 + 1);
					return ((KeyCode)keyCode).ToString();
			}
		}
	}
}
