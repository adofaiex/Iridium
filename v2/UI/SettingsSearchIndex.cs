using System.Collections.Generic;

namespace Iridium
{
	public static class SettingsSearchIndex
	{
		public sealed class Entry
		{
			public string LabelKey;
			public string Tab;
			public string? SubTab;
			public string? Section;
			public string? InfoKey;

			public Entry(string labelKey, string tab, string? subTab = null, string? section = null, string? infoKey = null)
			{
				LabelKey = labelKey;
				Tab = tab;
				SubTab = subTab;
				Section = section;
				InfoKey = infoKey;
			}
		}

		private static readonly List<Entry> _entries = Build();

		public static IReadOnlyList<Entry> Entries => _entries;

		private static List<Entry> Build()
		{
			var list = new List<Entry>();

			list.Add(new Entry("EnableOptimizer", "optimizer", "basics"));
			foreach (string key in OptimizerLayout.GetOptionKeys("basics"))
				if (key != "EnableOptimizer")
					list.Add(new Entry(key, "optimizer", "basics"));
			foreach (string key in OptimizerLayout.GetOptionKeys("gameplay"))
				list.Add(new Entry(key, "optimizer", "gameplay"));
			foreach (string key in OptimizerLayout.GetOptionKeys("fx"))
				list.Add(new Entry(key, "optimizer", "fx"));
			foreach (string key in OptimizerLayout.GetOptionKeys("advanced"))
				list.Add(new Entry(key, "optimizer", "advanced"));

			string[] general = {
				"Language", "PanelToggleHotkey", "RemoveNews", "HideBetaWatermark", "MoveAutoplayText",
				"ForceDifficultyUI", "EnableCircleArc", "AlwaysCountdown",
				"EnablePausePlanetTrail", "UIBehavior",
				"EnableJudgeTextCustomization", "ShowAsOffset", "JudgeText_TooEarly", "JudgeText_VeryEarly",
				"JudgeText_EarlyPerfect", "JudgeText_Perfect", "JudgeText_LatePerfect",
				"JudgeText_VeryLate", "JudgeText_TooLate", "JudgeText_Multipress",
				"JudgeText_FailMiss", "JudgeText_FailOverload",
			};
			foreach (string key in general)
				list.Add(new Entry(key, "general"));

			list.Add(new Entry("EnableEditorFloorOptimization", "editor", null, null, "EditorFloorOptimizations"));
			list.Add(new Entry("OptimizeEditorCameraDrag", "editor", null, null, "EditorFloorOptimizations"));
			list.Add(new Entry("OptimizeEditorSelection", "editor", null, null, "EditorFloorOptimizations"));
			string[] editor = {
				"IncrementalFloorInsert", "RangeBasedRedraw", "SkipRedundantRemakePath",
				"OptimizeOffsetFloorEvents", "SkipApplyEventsOnInsert",
				"EnableEditorShortcuts", "ShortcutSelectAll", "ShortcutDeselectAll",
				"ShortcutToggleVisibility", "ShortcutFocusDecoration", "ShortcutGoToFloor",
				"ShortcutSelectAllFloors", "ShortcutPopupSave", "ShortcutPopupDiscard",
				"CameraFollowOnFloorSelect",
			};
			foreach (string key in editor)
				list.Add(new Entry(key, "editor"));

			string[] compat = {
				"EnableLegacyPauseFix", "EnableNoFailTooEarly",
				"FixCameraRelativeDrag", "ForceAngleData",
				"ScaleFilterSpeedWithPitch", "IgnoreRequiredMods", "UseILPatch",
				"EnableV3LevelCompat", "LegacyFlashMode", "LegacyCamRelativeToMode",
			};
			foreach (string key in compat)
				list.Add(new Entry(key, "compatibility"));

			string[] audio = {
				"EnableHitSoundPitch", "EnableLobbyMusicPatch", "EnableCustomBpm",
				"EnableAsyncInput", "LobbyCustomMusic", "LobbyDefaultMusicPath",
				"LobbyFastMusicPath", "LobbyReloadMusic",
			};
			foreach (string key in audio)
				list.Add(new Entry(key, "audio"));

			return list;
		}
	}
}
