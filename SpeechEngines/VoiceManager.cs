using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Speech.Synthesis;

namespace TextNarrator
{
	/// <summary>
	/// Lists installed voices and the Piper voices available for optional setup.
	/// </summary>
	public class VoiceManager
	{
		private readonly Dictionary<string, VoiceInfo> _voiceMap;
		public VoiceManager()
		{
			_voiceMap = new Dictionary<string, VoiceInfo>();
		}

		/// <summary>
		/// Gets all available voices (always shows default Piper voices for download).
		/// </summary>
		public Task<List<VoiceInfo>> GetAvailableVoicesAsync()
		{
			List<VoiceInfo> voices = new List<VoiceInfo>();

			try
			{
				// Add Piper voices (always shows defaults, even if not downloaded).
				AddPiperVoices(voices);

				// Add Windows Modern voices.
				IEnumerable<VoiceInfo> winRtVoices = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices
					.OrderBy(v => v.DisplayName)
					.Select(v => new VoiceInfo
					{
						DisplayName = v.DisplayName,
						EngineType = SpeechEngineType.WinRT
					});

				voices.AddRange(winRtVoices);

				// Add System.Speech voices (avoiding duplicates).
				using (System.Speech.Synthesis.SpeechSynthesizer systemSynth = new System.Speech.Synthesis.SpeechSynthesizer())
				{
					ReadOnlyCollection<InstalledVoice> systemVoices = systemSynth.GetInstalledVoices();

					foreach (InstalledVoice voice in systemVoices.Where(v => v.Enabled))
					{
						string voiceName = voice.VoiceInfo.Name;

						if (!voices.Any(v => v.DisplayName == voiceName))
						{
							voices.Add(new VoiceInfo
							{
								DisplayName = voiceName,
								EngineType = SpeechEngineType.SystemSpeech
							});
						}
					}
				}

				voices.Add(new VoiceInfo
				{
					DisplayName = ChatterboxInstallation.MALE_VOICE_NAME,
					EngineType = SpeechEngineType.Chatterbox
				});
				voices.Add(new VoiceInfo
				{
					DisplayName = ChatterboxInstallation.FEMALE_VOICE_NAME,
					EngineType = SpeechEngineType.Chatterbox
				});

				// Build lookup map.
				_voiceMap.Clear();
				foreach (VoiceInfo voice in voices)
				{
					_voiceMap[voice.DisplayName] = voice;
				}

				return Task.FromResult(voices);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Error getting voices: {ex.Message}");
				throw;
			}
		}

		private void AddPiperVoices(List<VoiceInfo> voices)
		{
			HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (string directory in PiperInstallation.ModelDirectories)
			{
				if (!Directory.Exists(directory))
				{
					continue;
				}

				foreach (string file in Directory.EnumerateFiles(directory, "*.onnx"))
				{
					string key = Path.GetFileNameWithoutExtension(file);
					if (PiperInstallation.FindModel(key) != null && keys.Add(key))
					{
						voices.Add(new VoiceInfo { DisplayName = FormatPiperVoiceName(key), EngineType = SpeechEngineType.Piper, PiperModelKey = key });
					}
				}
			}

			foreach ((string key, string _, long _, string _, long _, string _) in PiperInstallation.DownloadableVoices)
			{
				if (keys.Add(key))
				{
					voices.Add(new VoiceInfo { DisplayName = FormatPiperVoiceName(key), EngineType = SpeechEngineType.Piper, PiperModelKey = key });
				}
			}
		}

		public List<string> GetAvailableModelsForDownload()
		{
			List<string> names = new List<string>();
			foreach ((string key, string _, long _, string _, long _, string _) in PiperInstallation.DownloadableVoices)
			{
				if (PiperInstallation.FindModel(key) == null)
				{
					names.Add(FormatPiperVoiceName(key));
				}
			}

			return names;
		}

		/// <summary>
		/// Formats a Piper model key into friendly name.
		/// </summary>
		private string FormatPiperVoiceName(string modelKey)
		{
			string[] parts = modelKey.Split('-');

			if (parts.Length < 2 || parts[1].Length == 0 || (parts.Length > 2 && parts[2].Length == 0))
			{
				return $"Piper: {modelKey}";
			}

			string locale = parts[0].Replace("_", "-");
			string voiceName = char.ToUpper(parts[1][0]) + parts[1].Substring(1);
			string quality = parts.Length > 2 ? $", {char.ToUpper(parts[2][0]) + parts[2].Substring(1)}" : "";

			return $"Piper: {voiceName} ({locale}{quality})";
		}

		public VoiceInfo? GetVoiceInfo(string displayName)
		{
			return _voiceMap.TryGetValue(displayName, out VoiceInfo? voiceInfo) ? voiceInfo : null;
		}

		/// <summary>
		/// Finds a preferred voice from the available voices.
		/// </summary>
		/// <param name="preferredNames">List of preferred voice names in priority order.</param>
		/// <returns>The display name of the first matching voice, or null if none found.</returns>
		public string? FindPreferredVoice(params string[] preferredNames)
		{
			foreach (string preferred in preferredNames)
			{
				foreach (VoiceInfo voice in _voiceMap.Values)
				{
					if (voice.DisplayName.Contains(preferred, StringComparison.OrdinalIgnoreCase) && (voice.PiperModelKey == null || PiperInstallation.IsReady(voice.PiperModelKey)))
					{
						return voice.DisplayName;
					}
				}
			}

			return null;
		}

		/// <summary>
		/// Gets the first non-header voice from the available voices.
		/// </summary>
		public string? GetFirstVoice()
		{
			return _voiceMap.Keys.FirstOrDefault();
		}
	}

	public enum SpeechEngineType
	{
		SystemSpeech,
		WinRT,
		Piper,
		Chatterbox
	}
	
	/// <summary>
	/// Information about a voice.
	/// </summary>
	public class VoiceInfo
	{
		public string DisplayName { get; set; } = string.Empty;
		public SpeechEngineType EngineType { get; set; }
		public string? PiperModelKey { get; set; }
	}
}
