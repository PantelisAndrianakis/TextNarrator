using System.Diagnostics;
using System.Threading.Channels;
using NAudio.Wave;

namespace TextNarrator
{
	internal sealed class ChatterboxSpeechEngine : ISpeechEngine
	{
		private readonly ChatterboxInstallation _installation;
		private readonly SemaphoreSlim _speechGate = new SemaphoreSlim(1);
		private readonly object _cancellationGate = new object();
		private CancellationTokenSource? _speech;
		private CancellationTokenSource? _preparationCancellation;
		private Task<bool>? _preparation;
		private ChatterboxOnnxModel? _model;
		private ChatterboxLanguageDetector? _detector;
		private FileStream? _lease;
		private volatile bool _disposed;
		private string _voiceName = ChatterboxInstallation.FEMALE_VOICE_NAME;
		private string _languageContext = string.Empty;
		private string _titleStatus = string.Empty;

		internal ChatterboxSpeechEngine(ChatterboxInstallation installation)
		{
			_installation = installation;
		}

		public string CurrentVoiceName => _voiceName;
		public bool IsSpeaking => Volatile.Read(ref _speech) != null;
		internal string TitleStatus => Volatile.Read(ref _titleStatus);
		internal event Action? TitleStatusChanged;

		public void SelectVoice(string voiceName)
		{
			if (voiceName != ChatterboxInstallation.MALE_VOICE_NAME && voiceName != ChatterboxInstallation.FEMALE_VOICE_NAME)
			{
				throw new ArgumentException("Unknown Chatterbox voice.", nameof(voiceName));
			}

			_voiceName = voiceName;
		}

		internal void SetLanguageContext(string document)
		{
			_languageContext = document[..Math.Min(document.Length, 2000)];
		}

		public Task<bool> SpeakAsync(string text, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(text))
			{
				return Task.FromResult(true);
			}

			return SpeakSentencesAsync(new[] { text }, 0, null, cancellationToken);
		}

		internal async Task<bool> SpeakSentencesAsync(IReadOnlyList<string> sentences, int startIndex, Action<int>? beginSentence, CancellationToken cancellationToken)
		{
			if (startIndex >= sentences.Count)
			{
				return true;
			}

			string voicePath = Path.Combine(_installation.ModelDirectory, _voiceName == ChatterboxInstallation.MALE_VOICE_NAME ? "male.wav" : "female.wav");
			string document = _languageContext;
			try
			{
				await _speechGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return false;
			}

			try
			{
				using CancellationTokenSource speech = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				lock (_cancellationGate)
				{
					ObjectDisposedException.ThrowIf(_disposed, this);
					_speech = speech;
				}

				CancellationToken token = speech.Token;
				try
				{
					// Run model initialization, inference and sound-device events away from the WinForms thread.
					await Task.Run(() => SpeakInBackgroundAsync(sentences, startIndex, beginSentence, document, voicePath, speech), token).ConfigureAwait(false);
					return true;
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					return false;
				}
				catch
				{
					await Task.Run(CloseModel).ConfigureAwait(false);
					throw;
				}
				finally
				{
					lock (_cancellationGate)
					{
						_speech = null;
					}
				}
			}
			finally
			{
				_speechGate.Release();
			}
		}

		internal void StartPreparing()
		{
			lock (_cancellationGate)
			{
				if (_disposed || _preparationCancellation?.IsCancellationRequested == true)
				{
					return;
				}

				if (_preparation != null && (!_preparation.IsCompleted || (_preparation.IsCompletedSuccessfully && _preparation.Result)))
				{
					return;
				}

				_preparationCancellation?.Dispose();
				_preparationCancellation = new CancellationTokenSource();
				CancellationToken token = _preparationCancellation.Token;
				SetTitleStatus("Loading Chatterbox…");
				_preparation = Task.Run(async () =>
				{
					try
					{
						await _speechGate.WaitAsync(token).ConfigureAwait(false);
						try
						{
							PrepareModel(token);
							return true;
						}
						finally
						{
							_speechGate.Release();
						}
					}
					catch (OperationCanceledException) when (token.IsCancellationRequested)
					{
						return false;
					}
					catch (Exception exception)
					{
						Debug.WriteLine(exception);
						return false;
					}
				});
			}
		}

		private void PrepareModel(CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			if (_model != null)
			{
				return;
			}

			SetTitleStatus("Loading Chatterbox…");
			try
			{
				_lease = _installation.OpenInstallationLock(false);
				if (!_installation.IsInstalled)
				{
					throw new InvalidOperationException("Chatterbox Multilingual is unavailable. Switch voices, then select a Chatterbox voice to download it.");
				}

				_detector = new ChatterboxLanguageDetector();
				_model = new ChatterboxOnnxModel(_installation.ModelDirectory, true, SetTitleStatus);
				_model.Prepare(token, message => Debug.WriteLine(message));
			}
			catch
			{
				CloseModel();
				throw;
			}
		}

		private async Task SpeakInBackgroundAsync(IReadOnlyList<string> sentences, int startIndex, Action<int>? beginSentence, string document, string voicePath, CancellationTokenSource speech)
		{
			const int LOOKAHEAD_SENTENCES = 5;
			CancellationToken token = speech.Token;
			PrepareModel(token);
			Channel<byte[]> buffered = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(LOOKAHEAD_SENTENCES)
			{
				SingleReader = true,
				SingleWriter = true
			});
			Task producer = Task.Run(async () =>
			{
				try
				{
					for (int index = startIndex; index < sentences.Count; index++)
					{
						// Wait before rendering so the sentence in progress uses one of the five slots.
						await buffered.Writer.WaitToWriteAsync(token).ConfigureAwait(false);
						token.ThrowIfCancellationRequested();
						byte[] bytes = RenderSentence(sentences[index], document, voicePath, token);
						await buffered.Writer.WriteAsync(bytes, token).ConfigureAwait(false);
					}
				}
				finally
				{
					buffered.Writer.TryComplete();
				}
			});

			try
			{
				for (int index = startIndex; index < sentences.Count; index++)
				{
					token.ThrowIfCancellationRequested();
					beginSentence?.Invoke(index);
					byte[] bytes = await buffered.Reader.ReadAsync(token).ConfigureAwait(false);
					token.ThrowIfCancellationRequested();

					using MemoryStream wave = new MemoryStream(bytes, false);
					using WaveFileReader audio = new WaveFileReader(wave);
					using WaveOutEvent output = new WaveOutEvent();
					TaskCompletionSource playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					output.PlaybackStopped += (_, result) =>
					{
						if (result.Exception == null)
						{
							playback.TrySetResult();
						}
						else
						{
							playback.TrySetException(result.Exception);
						}
					};
					output.Init(audio);
					output.Play();

					await playback.Task.WaitAsync(token).ConfigureAwait(false);
				}
			}
			catch (ChannelClosedException)
			{
				await producer.ConfigureAwait(false);
				throw;
			}
			finally
			{
				// Release cannot dispose the sessions while the producer is still rendering.
				if (!producer.IsCompleted)
				{
					speech.Cancel();
				}

				try
				{
					await producer.ConfigureAwait(false);
				}
				catch (Exception exception)
				{
					Debug.WriteLine(exception);
				}
			}
		}

		private byte[] RenderSentence(string text, string document, string voicePath, CancellationToken token)
		{
			string language = _detector!.Detect(text[..Math.Min(text.Length, 2000)], document);
			return _model!.Synthesize(text, language, voicePath, token);
		}

		public void StopImmediate()
		{
			lock (_cancellationGate)
			{
				_speech?.Cancel();
			}
		}

		internal async Task ReleaseAsync()
		{
			Task? preparation;
			lock (_cancellationGate)
			{
				_speech?.Cancel();
				_preparationCancellation?.Cancel();
				preparation = _preparation;
			}

			if (preparation != null)
			{
				await preparation.ConfigureAwait(false);
			}

			await _speechGate.WaitAsync().ConfigureAwait(false);
			try
			{
				await Task.Run(CloseModel).ConfigureAwait(false);
				lock (_cancellationGate)
				{
					_preparationCancellation?.Dispose();
					_preparationCancellation = null;
					_preparation = null;
				}
			}
			finally
			{
				_speechGate.Release();
			}
		}

		private void CloseModel()
		{
			try
			{
				_model?.Dispose();
				_detector?.Dispose();
			}
			finally
			{
				_model = null;
				_detector = null;
				_lease?.Dispose();
				_lease = null;
				SetTitleStatus(string.Empty);
			}
		}

		private void SetTitleStatus(string status)
		{
			if (Interlocked.Exchange(ref _titleStatus, status) != status)
			{
				TitleStatusChanged?.Invoke();
			}
		}

		public void Dispose()
		{
			_disposed = true;
			ReleaseAsync().GetAwaiter().GetResult();
		}
	}
}
