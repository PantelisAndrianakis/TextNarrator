using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.ML.OnnxRuntime;

namespace TextNarrator
{
	/// <summary>
	/// Generates local speech from the pinned Chatterbox Multilingual V3 ONNX graphs.
	/// </summary>
	internal sealed class ChatterboxOnnxModel : IDisposable
	{
		private const int SPEECH_VOCABULARY_SIZE = 6561;
		private const int END_OF_SPEECH = 6562;
		private const int MAX_TEXT_TOKENS = 2050;
		private const int MAX_SPEECH_TOKENS = 4096;
		private const int MAX_GENERATION_ATTEMPTS = 3;
		private readonly string _modelDirectory;
		private readonly bool _cudaRequested;
		private readonly Action<string>? _updateStatus;
		private readonly object _gate = new object();
		private readonly List<InferenceSession> _sessions = new List<InferenceSession>();
		private ChatterboxTokenizer? _tokenizer;
		private bool _tryCuda;
		private bool _disposed;

		internal bool UsesCuda { get; private set; }

		/// <summary>
		/// Records the model directory without loading neural network sessions.
		/// </summary>
		internal ChatterboxOnnxModel(string modelDirectory) : this(modelDirectory, false)
		{
		}

		internal ChatterboxOnnxModel(string modelDirectory, bool tryCuda, Action<string>? updateStatus = null)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
			_modelDirectory = Path.GetFullPath(modelDirectory);
			_tryCuda = tryCuda;
			_cudaRequested = tryCuda;
			_updateStatus = updateStatus;
		}

		/// <summary>
		/// Loads and retains the tokenizer and neural network sessions for later speech requests.
		/// Repeated calls reuse loaded sessions, and disposal waits for preparation to finish.
		/// </summary>
		internal void Prepare(CancellationToken cancellationToken, Action<string>? progress = null)
		{
			lock (_gate)
			{
				ObjectDisposedException.ThrowIf(_disposed, this);
				cancellationToken.ThrowIfCancellationRequested();
				_tokenizer ??= new ChatterboxTokenizer(_modelDirectory);
				if (_sessions.Count == 0)
				{
					string[] names = new string[] { "speech_encoder", "embed_tokens", "language_model_q4", "conditional_decoder" };
					foreach (string name in names)
					{
						string path = Path.Combine(_modelDirectory, "onnx", name + ".onnx");
						if (!File.Exists(path) || !File.Exists(path + "_data"))
						{
							throw new FileNotFoundException("A Chatterbox graph or weight file is missing.", path);
						}
					}

					using SessionOptions options = new SessionOptions();
					options.IntraOpNumThreads = 8;
					options.InterOpNumThreads = 1;
					if (_tryCuda)
					{
						try
						{
							string? cudaBin = Environment.GetEnvironmentVariable("TEXTNARRATOR_CUDA_BIN");
							if (string.IsNullOrWhiteSpace(cudaBin))
							{
								ChatterboxCudaInstallation local = new ChatterboxCudaInstallation();
								if (local.IsInstalled)
								{
									cudaBin = local.BinDirectory;
								}
								else
								{
									string config = Path.Combine(ChatterboxCudaInstallation.ChatterboxDirectory, "chatterbox-cuda-path.txt");
									if (!File.Exists(config))
									{
										config = Path.Combine(AppContext.BaseDirectory, "chatterbox-cuda-path.txt");
									}

									if (File.Exists(config))
									{
										cudaBin = File.ReadAllText(config).Trim();
									}
									else
									{
										string bundled = Path.Combine(AppContext.BaseDirectory, "Runtime", "Cuda", "bin");
										if (Directory.Exists(bundled))
										{
											cudaBin = bundled;
										}
									}
								}
							}

							if (!string.IsNullOrWhiteSpace(cudaBin))
							{
								if (!Path.IsPathFullyQualified(cudaBin) || cudaBin.Contains(Path.PathSeparator) || !Directory.Exists(cudaBin))
								{
									throw new DirectoryNotFoundException("The configured CUDA library folder was not found.");
								}

								string processPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
								string prefix = cudaBin + Path.PathSeparator;
								if (!processPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
								{
									Environment.SetEnvironmentVariable("PATH", prefix + processPath);
								}
							}

							using OrtCUDAProviderOptions cuda = new OrtCUDAProviderOptions();
							cuda.UpdateOptions(new Dictionary<string, string>
							{
								{ "device_id", "0" },
								{ "gpu_mem_limit", "2147483648" },
								{ "arena_extend_strategy", "kSameAsRequested" },
								{ "cudnn_conv_algo_search", "HEURISTIC" }
							});
							options.AppendExecutionProvider_CUDA(cuda);
							UsesCuda = true;
						}
						catch (Exception exception) when (exception is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException)
						{
							Debug.WriteLine(exception);
							_tryCuda = false;
							progress?.Invoke("NVIDIA CUDA unavailable. Loading Chatterbox on CPU.");
							Prepare(cancellationToken, progress);
							return;
						}
					}

					string titleDevice = UsesCuda ? "GPU" : "CPU";
					if (!UsesCuda && _cudaRequested)
					{
						titleDevice = "CPU fallback";
					}

					_updateStatus?.Invoke($"Loading Chatterbox ({titleDevice})…");
					try
					{
						for (int index = 0; index < names.Length; index++)
						{
							cancellationToken.ThrowIfCancellationRequested();
							string device = UsesCuda ? "NVIDIA CUDA" : "CPU";
							progress?.Invoke($"Loading speech model {index + 1} of 4 ({device}).");
							_sessions.Add(new InferenceSession(Path.Combine(_modelDirectory, "onnx", names[index] + ".onnx"), options));
							cancellationToken.ThrowIfCancellationRequested();
						}

						_updateStatus?.Invoke($"Chatterbox {titleDevice}");
					}
					catch (OnnxRuntimeException exception) when (UsesCuda && !cancellationToken.IsCancellationRequested && IsCudaFailure(exception))
					{
						Debug.WriteLine(exception);
						_tryCuda = false;
						ClearSessions();
						progress?.Invoke("NVIDIA CUDA unavailable. Loading Chatterbox on CPU.");
						Prepare(cancellationToken, progress);
					}
					catch
					{
						ClearSessions();
						throw;
					}
				}
			}
		}

		/// <summary>
		/// Returns mono 24000 Hz PCM16 WAV audio and reports model loading and generation progress.
		/// Cancellation interrupts graph execution, while session construction finishes before cancellation cleanup.
		/// </summary>
		internal byte[] Synthesize(string text, string language, string referencePath, CancellationToken cancellationToken, Action<string>? progress = null)
		{
			for (int attempt = 0; ; attempt++)
			{
				try
				{
					return SynthesizeCore(text, language, referencePath, cancellationToken, progress, attempt);
				}
				catch (ChatterboxGenerationException) when (attempt < MAX_GENERATION_ATTEMPTS - 1)
				{
					cancellationToken.ThrowIfCancellationRequested();
				}
			}
		}

		private byte[] SynthesizeCore(string text, string language, string referencePath, CancellationToken cancellationToken, Action<string>? progress, int attempt)
		{
			lock (_gate)
			{
				ObjectDisposedException.ThrowIf(_disposed, this);
				cancellationToken.ThrowIfCancellationRequested();

				_tokenizer ??= new ChatterboxTokenizer(_modelDirectory);
				long[] inputIds = _tokenizer.Encode(text, language);
				if (inputIds.Length > MAX_TEXT_TOKENS)
				{
					throw new InvalidDataException("This sentence exceeds Chatterbox's text context.");
				}

				int generationLimit = Math.Clamp(inputIds.Length * 5, 600, MAX_SPEECH_TOKENS);
				ArgumentException.ThrowIfNullOrWhiteSpace(referencePath);
				FileInfo reference = new FileInfo(Path.GetFullPath(referencePath));
				if (!reference.Exists || reference.Length > 24000 * 30 * 4 + 65536)
				{
					throw new InvalidDataException("Voice reference is missing or exceeds the 30-second size limit.");
				}

				float[] voice = ChatterboxWaveAudio.Decode(File.ReadAllBytes(reference.FullName));
				Prepare(cancellationToken, progress);

				using RunOptions runOptions = new RunOptions();
				using CancellationTokenRegistration cancellation = cancellationToken.Register(() => runOptions.Terminate = true);
				try
				{
					progress?.Invoke("Encoding the reference voice.");
					using OrtValue audio = OrtValue.CreateTensorValueFromMemory(voice, new long[] { 1, voice.Length });
					using IDisposableReadOnlyCollection<OrtValue> conditions = _sessions[0].Run(runOptions, new string[] { "audio_values" }, new OrtValue[] { audio }, _sessions[0].OutputNames);
					long[] positions = new long[inputIds.Length];
					for (int index = 0; index < positions.Length; index++)
					{
						positions[index] = inputIds[index] >= 6561 ? 0 : index - 1;
					}

					string[] modelInputNames = new string[62];
					modelInputNames[0] = "inputs_embeds";
					modelInputNames[1] = "attention_mask";
					string[] modelOutputNames = new string[61];
					modelOutputNames[0] = "logits";
					List<OrtValue> emptyCache = new List<OrtValue>(60);
					IDisposableReadOnlyCollection<OrtValue>? previous = null;
					List<long> generated = new List<long>();
					HashSet<int> seen = new HashSet<int> { SPEECH_VOCABULARY_SIZE };
					int attentionLength = 0;
					bool ended = false;
					bool retry = attempt > 0;
					bool finalAttempt = attempt == MAX_GENERATION_ATTEMPTS - 1;
					float repetitionPenalty = retry ? 1.35f : 1.2f;
					float exaggerationValue = finalAttempt ? 0.75f : 0.5f;
					int frozenTokenLimit = retry ? 24 : 16;
					int previousToken = -1;
					int consecutiveTokens = 0;
					try
					{
						for (int layer = 0; layer < 30; layer++)
						{
							modelInputNames[2 + layer * 2] = $"past_key_values.{layer}.key";
							modelInputNames[3 + layer * 2] = $"past_key_values.{layer}.value";

							// The graph declares all keys before all values. Request matching pairs for the next step.
							modelOutputNames[1 + layer * 2] = $"present.{layer}.key";
							modelOutputNames[2 + layer * 2] = $"present.{layer}.value";
							emptyCache.Add(OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), new long[] { 1, 16, 0, 64 }));
							emptyCache.Add(OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), new long[] { 1, 16, 0, 64 }));
						}

						for (int step = 0; step < generationLimit; step++)
						{
							cancellationToken.ThrowIfCancellationRequested();
							using OrtValue ids = OrtValue.CreateTensorValueFromMemory(inputIds, new long[] { 1, inputIds.Length });
							using OrtValue position = OrtValue.CreateTensorValueFromMemory(positions, new long[] { 1, positions.Length });
							using OrtValue exaggeration = OrtValue.CreateTensorValueFromMemory(new float[] { exaggerationValue }, new long[] { 1 });
							using IDisposableReadOnlyCollection<OrtValue> embedding = _sessions[1].Run(runOptions, new string[] { "input_ids", "position_ids", "exaggeration" }, new OrtValue[] { ids, position, exaggeration }, _sessions[1].OutputNames);
							OrtValue? combined = null;
							try
							{
								OrtValue embeddings = embedding[0];
								if (step == 0)
								{
									long[] shape = embeddings.GetTensorTypeAndShape().Shape;
									long[] conditionShape = conditions[0].GetTensorTypeAndShape().Shape;
									ReadOnlySpan<float> prefix = conditions[0].GetTensorDataAsSpan<float>();
									ReadOnlySpan<float> suffix = embeddings.GetTensorDataAsSpan<float>();
									float[] joined = new float[prefix.Length + suffix.Length];
									prefix.CopyTo(joined);
									suffix.CopyTo(joined.AsSpan(prefix.Length));
									attentionLength = checked((int)(conditionShape[1] + shape[1]));
									combined = OrtValue.CreateTensorValueFromMemory(joined, new long[] { 1, attentionLength, shape[2] });
									embeddings = combined;
								}

								long[] mask = new long[attentionLength];
								Array.Fill(mask, 1L);
								using OrtValue attention = OrtValue.CreateTensorValueFromMemory(mask, new long[] { 1, attentionLength });
								OrtValue[] modelInputs = new OrtValue[62];
								modelInputs[0] = embeddings;
								modelInputs[1] = attention;
								for (int index = 0; index < 60; index++)
								{
									modelInputs[index + 2] = previous == null ? emptyCache[index] : previous[index + 1];
								}

								IDisposableReadOnlyCollection<OrtValue> next = _sessions[2].Run(runOptions, modelInputNames, modelInputs, modelOutputNames);
								previous?.Dispose();
								previous = next;
								ReadOnlySpan<float> logits = previous[0].GetTensorDataAsSpan<float>();
								long[] logitsShape = previous[0].GetTensorTypeAndShape().Shape;
								int vocabularySize = checked((int)logitsShape[^1]);
								int start = logits.Length - vocabularySize;
								int candidates = retry ? Math.Min(vocabularySize, END_OF_SPEECH + 1) : vocabularySize;
								// Let recovery take a different path when one code still dominates.
								int blockedToken = finalAttempt && consecutiveTokens >= frozenTokenLimit - 1 ? previousToken : -1;
								int nextToken = -1;
								float best = float.NegativeInfinity;
								for (int token = 0; token < candidates; token++)
								{
									float score = logits[start + token];
									if (!float.IsFinite(score))
									{
										throw new InvalidDataException("Language model returned non-finite scores.");
									}

									if (seen.Contains(token))
									{
										score = score < 0 ? score * repetitionPenalty : score / repetitionPenalty;
									}

									if (token != blockedToken && score > best)
									{
										best = score;
										nextToken = token;
									}
								}

								if (nextToken == END_OF_SPEECH)
								{
									ended = true;
									break;
								}

								// The language model also emits control tokens outside the vocoder's vocabulary.
								if (nextToken < SPEECH_VOCABULARY_SIZE)
								{
									generated.Add(nextToken);
								}

								consecutiveTokens = nextToken == previousToken ? consecutiveTokens + 1 : 1;
								previousToken = nextToken;
								if (consecutiveTokens >= frozenTokenLimit)
								{
									throw new ChatterboxGenerationException("Chatterbox repeated the same audio token without advancing.");
								}

								seen.Add(nextToken);
								inputIds = new long[] { nextToken };
								positions = new long[] { step + 1 };
								attentionLength++;
								if (step % 25 == 0)
								{
									progress?.Invoke($"Generating speech: {step + 1}/{generationLimit} tokens.");
								}
							}
							finally
							{
								combined?.Dispose();
							}
						}
					}
					finally
					{
						previous?.Dispose();
						foreach (OrtValue value in emptyCache)
						{
							value.Dispose();
						}
					}

					if (!ended || generated.Count < 2)
					{
						throw new ChatterboxGenerationException($"Speech did not finish within {generationLimit} tokens or produced no speech.");
					}

					cancellationToken.ThrowIfCancellationRequested();
					progress?.Invoke("Decoding speech audio.");
					ReadOnlySpan<long> prompt = conditions[1].GetTensorDataAsSpan<long>();
					long[] speechTokens = new long[prompt.Length + generated.Count];
					prompt.CopyTo(speechTokens);
					generated.CopyTo(speechTokens, prompt.Length);
					using OrtValue speech = OrtValue.CreateTensorValueFromMemory(speechTokens, new long[] { 1, speechTokens.Length });
					using IDisposableReadOnlyCollection<OrtValue> decoded = _sessions[3].Run(runOptions, new string[] { "speech_tokens", "speaker_embeddings", "speaker_features" }, new OrtValue[] { speech, conditions[2], conditions[3] }, _sessions[3].OutputNames);
					cancellationToken.ThrowIfCancellationRequested();
					long[] audioShape = decoded[0].GetTensorTypeAndShape().Shape;
					for (int dimension = 0; dimension < audioShape.Length - 1; dimension++)
					{
						if (audioShape[dimension] != 1)
						{
							throw new InvalidDataException("Decoder returned audio with unexpected dimensions.");
						}
					}

					ReadOnlySpan<float> samples = decoded[0].GetTensorDataAsSpan<float>();
					// The last V3 speech token is generated with degraded attention and adds a noisy tail.
					if (samples.Length <= 960)
					{
						throw new InvalidDataException("The decoder returned no usable speech.");
					}

					int usableSamples = Math.Min(samples.Length, (generated.Count - 1) * 960);
					return ChatterboxWaveAudio.Encode(samples[..usableSamples]);
				}
				catch (OnnxRuntimeException exception) when (cancellationToken.IsCancellationRequested)
				{
					throw new OperationCanceledException("Speech generation was canceled.", exception, cancellationToken);
				}
				catch (OnnxRuntimeException exception) when (UsesCuda && IsCudaFailure(exception))
				{
					Debug.WriteLine(exception);
					_tryCuda = false;
					ClearSessions();
					progress?.Invoke("NVIDIA CUDA unavailable. Continuing on CPU.");
					return SynthesizeCore(text, language, referencePath, cancellationToken, progress, attempt);
				}
			}
		}

		private static bool IsCudaFailure(OnnxRuntimeException exception)
		{
			string detail = exception.Message;
			if (!detail.StartsWith("[ErrorCode:Fail]", StringComparison.Ordinal) && !detail.StartsWith("[ErrorCode:EngineError]", StringComparison.Ordinal) && !detail.StartsWith("[ErrorCode:RuntimeException]", StringComparison.Ordinal))
			{
				return false;
			}

			return detail.Contains("cuda", StringComparison.OrdinalIgnoreCase) || detail.Contains("cudnn", StringComparison.OrdinalIgnoreCase) || detail.Contains("cublas", StringComparison.OrdinalIgnoreCase);
		}

		private void ClearSessions()
		{
			foreach (InferenceSession session in _sessions)
			{
				session.Dispose();
			}

			_sessions.Clear();
			UsesCuda = false;
		}

		/// <summary>
		/// Releases cached sessions after any active synthesis call finishes.
		/// </summary>
		public void Dispose()
		{
			lock (_gate)
			{
				if (_disposed)
				{
					return;
				}

				_disposed = true;
				ClearSessions();
			}
		}
	}

	internal sealed class ChatterboxGenerationException : Exception
	{
		internal ChatterboxGenerationException(string message) : base(message)
		{
		}
	}
}
