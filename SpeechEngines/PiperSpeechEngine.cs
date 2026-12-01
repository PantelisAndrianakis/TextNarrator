using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

namespace TextNarrator
{
	/// <summary>
	/// Piper TTS with progress notifications and sentence-by-sentence playback.
	/// Text preprocessing handled by TextProcessor (shared with all engines).
	/// </summary>
	public class PiperSpeechEngine : ISpeechEngine
	{
		private string _piperExePath = "";
		private string _modelPath = "";
		private string _currentVoiceName = "";
		private bool _isSpeaking = false;
		private WaveOutEvent? _waveOut;
		private CancellationTokenSource? _playbackCts;
		private int _sampleRate = 22050;

		public string CurrentVoiceName => _currentVoiceName;
		public bool IsSpeaking => _isSpeaking;

		// Progress events for UI notifications.
		public event EventHandler<string>? StatusChanged;
		public event EventHandler<int>? SentenceChanged;
		public event EventHandler? PlaybackCompleted;

		public Task InitializeAsync(string? modelKey = null)
		{
			SelectVoice(modelKey ?? "en_GB-alan-medium");
			return Task.CompletedTask;
		}

		private void OnStatusChanged(string status)
		{
			StatusChanged?.Invoke(this, status);
		}

		private void OnSentenceChanged(int sentenceIndex)
		{
			SentenceChanged?.Invoke(this, sentenceIndex);
		}

		private void OnPlaybackCompleted()
		{
			PlaybackCompleted?.Invoke(this, EventArgs.Empty);
		}

		public void SelectVoice(string voiceName)
		{
			string engine = PiperInstallation.FindEngine() ?? throw new InvalidOperationException("The Piper engine requires setup.");
			string model = PiperInstallation.FindModel(voiceName) ?? throw new InvalidOperationException("The selected Piper voice requires setup.");
			using JsonDocument settings = JsonDocument.Parse(File.ReadAllText(model + ".json"));
			int sampleRate = 22050;
			if (settings.RootElement.TryGetProperty("audio", out JsonElement audio) && audio.TryGetProperty("sample_rate", out JsonElement rate) && rate.TryGetInt32(out int configuredRate) && configuredRate > 0)
			{
				sampleRate = configuredRate;
			}

			_piperExePath = engine;
			_modelPath = model;
			_sampleRate = sampleRate;
			_currentVoiceName = voiceName;
			OnStatusChanged("Ready");
		}

		private async Task<byte[]?> GenerateSentenceAudioAsync(string sentence, CancellationToken cancellationToken)
		{
			try
			{
				var startInfo = new ProcessStartInfo
				{
					FileName = _piperExePath,
					WorkingDirectory = Path.GetDirectoryName(_piperExePath)!,
					Arguments = $"--model \"{_modelPath}\" --output-raw --quiet",
					UseShellExecute = false,
					RedirectStandardInput = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true,
					StandardInputEncoding = Encoding.UTF8
				};

				using var process = new Process { StartInfo = startInfo };
				process.Start();

				await process.StandardInput.WriteLineAsync(sentence);
				await process.StandardInput.FlushAsync();
				process.StandardInput.Close();

				Task<byte[]> outputTask = Task.Run(async () =>
				{
					var ms = new MemoryStream();
					await process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken);
					return ms.ToArray();
				}, cancellationToken);

				await process.WaitForExitAsync(cancellationToken);

				return await outputTask;
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Error generating audio: {ex.Message}");
				return null;
			}
		}

		public async Task<bool> SpeakAsync(string text, CancellationToken cancellationToken)
		{
			if (string.IsNullOrEmpty(_piperExePath) || string.IsNullOrEmpty(_modelPath))
			{
				Debug.WriteLine("Piper not initialized");
				return false;
			}

			_playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

			try
			{
				_isSpeaking = true;

				// Text is already preprocessed by TextProcessor in MainForm.
				List<string> sentences = TextProcessor.SplitIntoSentences(text);
				Debug.WriteLine($"Split into {sentences.Count} sentences");

				if (sentences.Count == 0)
				{
					OnStatusChanged("No text to read");
					return false;
				}

				// Notify: converting first sentence.
				OnStatusChanged($"Converting sentence 1/{sentences.Count}...");

				// Pre-generate first sentence.
				int currentSentenceIndex = 0;
				byte[]? currentAudio = await GenerateSentenceAudioAsync(sentences[0], _playbackCts.Token);

				if (currentAudio == null || currentAudio.Length == 0)
				{
					Debug.WriteLine("Failed to generate audio for first sentence");
					OnStatusChanged("Error: Failed to convert text");
					return false;
				}

				// Process sentences one by one.
				while (currentSentenceIndex < sentences.Count && !_playbackCts.Token.IsCancellationRequested)
				{
					// Start generating next sentence while playing current.
					Task<byte[]?>? nextAudioTask = null;
					if (currentSentenceIndex + 1 < sentences.Count)
					{
						int nextIndex = currentSentenceIndex + 1;
						nextAudioTask = Task.Run(async () =>
						{
							OnStatusChanged($"Converting sentence {nextIndex + 1}/{sentences.Count}...");
							return await GenerateSentenceAudioAsync(sentences[nextIndex], _playbackCts.Token);
						});
					}

					// Notify UI which sentence is playing.
					OnSentenceChanged(currentSentenceIndex);
					OnStatusChanged($"Reading sentence {currentSentenceIndex + 1}/{sentences.Count}");

					// Play current sentence.
					Debug.WriteLine($"Playing sentence {currentSentenceIndex + 1}/{sentences.Count}");
					bool playSuccess = await PlayAudioAsync(currentAudio, _playbackCts.Token);

					if (!playSuccess || _playbackCts.Token.IsCancellationRequested)
					{
						nextAudioTask?.Wait(100);
						OnStatusChanged("Stopped");
						return false;
					}

					// Move to next sentence.
					currentSentenceIndex++;

					// Get the pre-generated next audio.
					if (nextAudioTask != null)
					{
						currentAudio = await nextAudioTask;
						if (currentAudio == null || currentAudio.Length == 0)
						{
							Debug.WriteLine($"Failed to generate audio for sentence {currentSentenceIndex + 1}");
							OnStatusChanged("Error: Failed to convert text");
							return false;
						}
					}
				}

				// Completed successfully.
				OnStatusChanged("Ready");
				OnPlaybackCompleted();
				return true;
			}
			catch (OperationCanceledException)
			{
				OnStatusChanged("Stopped");
				return false;
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Error in speak: {ex.Message}");
				OnStatusChanged($"Error: {ex.Message}");
				return false;
			}
			finally
			{
				_isSpeaking = false;
			}
		}

		private async Task<bool> PlayAudioAsync(byte[] audioData, CancellationToken cancellationToken)
		{
			try
			{
				using var ms = new MemoryStream(audioData);
				var waveFormat = new WaveFormat(_sampleRate, 16, 1);
				using var rawSource = new RawSourceWaveStream(ms, waveFormat);

				_waveOut = new WaveOutEvent();
				_waveOut.Init(rawSource);

				var playbackComplete = new TaskCompletionSource<bool>();
				_waveOut.PlaybackStopped += (s, e) => playbackComplete.TrySetResult(true);

				_waveOut.Play();

				while (_waveOut.PlaybackState == NAudio.Wave.PlaybackState.Playing)
				{
					if (cancellationToken.IsCancellationRequested)
					{
						_waveOut.Stop();
						return false;
					}
					await Task.Delay(50, cancellationToken);
				}

				await playbackComplete.Task;
				return true;
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Playback error: {ex.Message}");
				return false;
			}
			finally
			{
				_waveOut?.Dispose();
				_waveOut = null;
			}
		}

		public void StopImmediate()
		{
			try
			{
				_playbackCts?.Cancel();
				_waveOut?.Stop();
				_isSpeaking = false;
				OnStatusChanged("Ready");
			}
			catch
			{
				// Stop errors are non-critical.
			}
		}

		public void Dispose()
		{
			StopImmediate();
			_waveOut?.Dispose();
			_playbackCts?.Dispose();
		}
	}
}
