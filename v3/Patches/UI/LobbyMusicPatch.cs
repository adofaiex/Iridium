using Iridium.Config;
using System;
using System.Collections;
using System.IO;
using ADOFAI;
using UnityEngine;
using UnityEngine.SceneManagement;
using HarmonyLib;
using Iridium;

namespace Iridium.Patches.UI
{
	[HarmonyPatch(typeof(scnLevelSelect), "Awake")]
	[IriPatch(Path = "ui/lobbyMusic", Pre = typeof(LobbyMusicSettings), Condition = "enableLobbyMusicPatch")]
	public static class LobbyMusicPatch
	{
		private static bool _defaultReady;
		private static bool _fastReady;
		private static bool _defaultApplied;
		private static bool _fastApplied;
		private static AudioClip? _defaultBgm;
		private static AudioClip? _fastBgm;
		private static AudioClip? _vanillaDefaultBgm;
		private static AudioClip? _vanillaFastBgm;
		private static float _vanillaDefaultVolume = 1f;
		private static float _vanillaFastVolume;
		private static bool _vanillaDefaultWasPlaying;
		private static bool _vanillaFastWasPlaying;
		private static bool _capturedVanilla;
		private static bool _customMusicApplied;
		private static scrConductor? _capturedConductor;
		private static AudioSource? _capturedDefaultSource;
		private static AudioSource? _capturedFastSource;
		private static int _capturedSceneHandle;
		private static AudioClip? _appliedDefaultClip;
		private static AudioClip? _appliedFastClip;
		private static float _vanillaDefaultPitch;
		private static float _vanillaFastPitch;
		private static float _vanillaDefaultTime;
		private static float _vanillaFastTime;
		private static int _defaultLoadGeneration;
		private static int _fastLoadGeneration;

		[HarmonyPostfix]
		public static void Postfix()
		{
			ReloadFromSettings();
		}

		private static void CaptureVanillaMusic()
		{
			if (scrConductor.instance == null) return;
			if (_capturedVanilla && IsCapturedTarget()) return;
			_customMusicApplied = false;
			_defaultApplied = false;
			_fastApplied = false;
			_capturedConductor = scrConductor.instance;
			_capturedDefaultSource = scrConductor.instance.song;
			_capturedFastSource = scrConductor.instance.song2;
			_capturedSceneHandle = SceneManager.GetActiveScene().handle;
			_vanillaDefaultBgm = scrConductor.instance.song.clip;
			_vanillaFastBgm = scrConductor.instance.song2.clip;
			_vanillaDefaultVolume = scrConductor.instance.song.volume;
			_vanillaFastVolume = scrConductor.instance.song2.volume;
			_vanillaDefaultPitch = scrConductor.instance.song.pitch;
			_vanillaFastPitch = scrConductor.instance.song2.pitch;
			_vanillaDefaultTime = scrConductor.instance.song.time;
			_vanillaFastTime = scrConductor.instance.song2.time;
			_vanillaDefaultWasPlaying = scrConductor.instance.song.isPlaying;
			_vanillaFastWasPlaying = scrConductor.instance.song2.isPlaying;
			_capturedVanilla = true;
		}

		private static bool IsCapturedTarget() => _capturedVanilla
			&& IsCurrentTarget(_capturedConductor, _capturedDefaultSource, _capturedFastSource, _capturedSceneHandle);

		private static bool IsCurrentTarget(scrConductor? conductor, AudioSource? defaultSource, AudioSource? fastSource, int sceneHandle)
		{
			return ADOBase.isLevelSelect && conductor != null && defaultSource != null && fastSource != null
				&& ReferenceEquals(scrConductor.instance, conductor)
				&& ReferenceEquals(conductor.song, defaultSource)
				&& ReferenceEquals(conductor.song2, fastSource)
				&& SceneManager.GetActiveScene().handle == sceneHandle;
		}

		private static void RestoreVanillaMusic()
		{
			if (_customMusicApplied && IsCapturedTarget())
			{
				var defaultSong = _capturedDefaultSource!;
				var fastSong = _capturedFastSource!;
				// Do not replace audio subsequently installed by the game or another mod.
				if (_defaultApplied && ReferenceEquals(defaultSong.clip, _appliedDefaultClip))
				{
					defaultSong.Stop();
					defaultSong.clip = _vanillaDefaultBgm;
					defaultSong.volume = _vanillaDefaultVolume;
					defaultSong.pitch = _vanillaDefaultPitch;
					if (_vanillaDefaultBgm != null) defaultSong.time = _vanillaDefaultTime;
					if (_vanillaDefaultWasPlaying) defaultSong.Play();
				}
				if (_fastApplied && ReferenceEquals(fastSong.clip, _appliedFastClip))
				{
					fastSong.Stop();
					fastSong.clip = _vanillaFastBgm;
					fastSong.volume = _vanillaFastVolume;
					fastSong.pitch = _vanillaFastPitch;
					if (_vanillaFastBgm != null) fastSong.time = _vanillaFastTime;
					if (_vanillaFastWasPlaying) fastSong.Play();
				}
			}
			_customMusicApplied = false;
			_capturedVanilla = false;
			_defaultApplied = false;
			_fastApplied = false;
		}

		public static void ReloadFromSettings()
		{
			if (!Main.Settings.lobbyMusic.enableLobbyMusicPatch || !Main.Settings.lobbyMusic.customMusic)
			{
				PrepareForModDisable();
				return;
			}

			StartLoad(true, Main.Settings.lobbyMusic.defaultMusicPath);
			StartLoad(false, Main.Settings.lobbyMusic.fastMusicPath);
		}

		public static void PrepareForModDisable()
		{
			_defaultLoadGeneration++;
			_fastLoadGeneration++;
			_defaultReady = false;
			_fastReady = false;
			_defaultBgm = null;
			_fastBgm = null;
			RestoreVanillaMusic();
		}

		public static void StartLoad(bool loadDefault, string? path)
		{
			if (!Main.Settings.lobbyMusic.enableLobbyMusicPatch || !Main.Settings.lobbyMusic.customMusic) return;
			var conductor = scrConductor.instance;
			if (conductor == null || conductor.song == null || conductor.song2 == null || !ADOBase.isLevelSelect) return;
			int generation = loadDefault ? ++_defaultLoadGeneration : ++_fastLoadGeneration;
			conductor.StartCoroutine(LoadMusicCo(loadDefault, path, conductor, conductor.song, conductor.song2, SceneManager.GetActiveScene().handle, generation));
		}

		private static IEnumerator LoadMusicCo(bool loadDefault, string? path, scrConductor conductor, AudioSource defaultSource, AudioSource fastSource, int sceneHandle, int generation)
		{
			if (loadDefault)
			{
				_defaultReady = false;
				_defaultBgm = null;
			}
			else
			{
				_fastReady = false;
				_fastBgm = null;
			}

			AudioClip? clip = null;
			if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
			{
				Main.Logger?.Log($"[LobbyMusic] start loading '{path}', default={loadDefault}");

				clip = AudioManager.Instance.FindOrLoadAudioClip(Path.GetFileName(path) + "*external", null);
				if (clip == null)
				{
					IEnumerator load = AudioManager.Instance.FindOrLoadAudioClipExternal(path, false, 0f);
					yield return load;
					RDAudioLoadResult result = (RDAudioLoadResult)load.Current;
					if ((int)result.type == 0)
					{
						clip = result.clip;
					}
					else
					{
						Main.Logger?.Log($"[LobbyMusic] load failed: {result.type}");
					}
				}

				Main.Logger?.Log($"[LobbyMusic] end loading '{path}', default={loadDefault}");
			}

			// Reject stale completions before publishing a clip or touching a current source.
			if (!Main.Settings.lobbyMusic.enableLobbyMusicPatch || !Main.Settings.lobbyMusic.customMusic
				|| generation != (loadDefault ? _defaultLoadGeneration : _fastLoadGeneration)
				|| !IsCurrentTarget(conductor, defaultSource, fastSource, sceneHandle))
				yield break;
			if (loadDefault)
			{
				_defaultReady = true;
				_defaultBgm = clip;
			}
			else
			{
				_fastReady = true;
				_fastBgm = clip;
			}

			TryApplyLoadedClips();
		}

		public static void TryApplyLoadedClips()
		{
			if (scrConductor.instance == null || scrConductor.instance.song == null
				|| scrConductor.instance.song2 == null || !ADOBase.isLevelSelect
				|| (!_defaultReady && !_fastReady)) return;

			if (!Main.Settings.lobbyMusic.enableLobbyMusicPatch || !Main.Settings.lobbyMusic.customMusic)
			{
				return;
			}

			bool fast = Main.Settings.lobbyMusic.fastMusic;
			CaptureVanillaMusic();
			if (!IsCapturedTarget()) return;
			_customMusicApplied = true;

			if (_defaultReady)
			{
				_defaultReady = false;
				_defaultApplied = true;
				_appliedDefaultClip = _defaultBgm;
				if ((scrConductor.instance.song.clip = _defaultBgm) is null)
				{
					scrConductor.instance.song.Stop();
				}
				else
				{
					scrConductor.instance.song.volume = fast ? 0f : 1f;
					scrConductor.instance.song.pitch = 1f;
					scrConductor.instance.song.Stop();
					if (!fast) scrConductor.instance.song.Play();
				}
			}

			if (_fastReady)
			{
				_fastReady = false;
				_fastApplied = true;
				_appliedFastClip = _fastBgm;
				if ((scrConductor.instance.song2.clip = _fastBgm) is null)
				{
					scrConductor.instance.song2.Stop();
				}
				else
				{
					scrConductor.instance.song2.pitch = 1f;
					scrConductor.instance.song2.Stop();
					if (fast) scrConductor.instance.song2.Play();

					if (fast)
					{
						if (!_defaultApplied) _appliedDefaultClip = scrConductor.instance.song.clip;
						_defaultApplied = true;
						scrConductor.instance.song.volume = 0f;
					}
					scrConductor.instance.song2.volume = fast ? 1f : 0f;
				}
			}
		}
	}
}
