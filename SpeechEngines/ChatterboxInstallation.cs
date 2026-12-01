using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TextNarrator
{
	internal sealed class ChatterboxInstallation
	{
		internal const string MALE_VOICE_NAME = "Chatterbox Multilingual (Male)";
		internal const string FEMALE_VOICE_NAME = "Chatterbox Multilingual (Female)";
		private const string MODEL_URL = "https://huggingface.co/Masterx/chatterbox-multilingual-v3-ONNX/resolve/19b94afe41de738624b2f3afc75b4cd56221fbeb/";
		private const string TEXT_URL = "https://huggingface.co/KitsuMate/chatterbox-multilingual-v3-onnx/resolve/3f44461db006cc1ffb553cda02d6f6841125288a/";
		private const string VOICES_URL = "https://huggingface.co/datasets/miragea/voice-cloning-reference-clips/resolve/8f5c11aa41eed6dd4e54368386c351deab3847c6/";
		private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
		private static readonly (string Url, string Name, long Length, string Hash)[] _assets =
		[
			(MODEL_URL + "onnx/speech_encoder.onnx", "onnx/speech_encoder.onnx", 1204600, "012A9583C0A9560AFA11307B585F1E799FCA0E1701BDAE53FA34766DA78F8EAE"),
			(MODEL_URL + "onnx/speech_encoder.onnx_data", "onnx/speech_encoder.onnx_data", 591274880, "F1F663A1A03AA885F8F0FCAA730DD8DFBCE8CAAD514093B13C9682A4A2842990"),
			(MODEL_URL + "onnx/embed_tokens.onnx", "onnx/embed_tokens.onnx", 17616, "C8DD692EE8DFC9099BAF39C8074E9BCC0A760E8C25AE1CAC4A8C62C7CF4536BC"),
			(MODEL_URL + "onnx/embed_tokens.onnx_data", "onnx/embed_tokens.onnx_data", 68808704, "D263116BEC8AE582953C99BDFFA9ECD53914D1AE2732DA8455E361ED5BAA2A9A"),
			(MODEL_URL + "onnx/language_model_q4.onnx", "onnx/language_model_q4.onnx", 228633, "91846C24706116F87B39AAC5B13AA1A67243B6F973BC433327D143B8EFF9FDE6"),
			(MODEL_URL + "onnx/language_model_q4.onnx_data", "onnx/language_model_q4.onnx_data", 353621248, "621A963492F871CCC841592C6CA117BF88DBEA4C0C25D61BE4391197C8B878B0"),
			(MODEL_URL + "onnx/conditional_decoder.onnx", "onnx/conditional_decoder.onnx", 6371670, "F494D8FED14F269E969A58CCBD627CDFB5EB889D0816C7FDE09621FDCB160128"),
			(MODEL_URL + "onnx/conditional_decoder.onnx_data", "onnx/conditional_decoder.onnx_data", 533970816, "F41F149C1A30C273133739E873294E28DBC3C4AE6376B0A501E9CD21DE286835"),
			(MODEL_URL + "tokenizer.json", "tokenizer.json", 72765, "8763BB615F5E0AD49FBB53B65D371E37961F64BB0A55B96C0205F4A59BA5BE13"),
			(MODEL_URL + "LICENSE", "LICENSE", 1068, "4543F6777ABEDE354F09BC2BA6580BD475C364E7D6F39315BF9D315D033B48F4"),
			(MODEL_URL + "NOTICE.md", "NOTICE.md", 396, "FB16B543ECFFA869B83607D2A2488E89690C8AF0540364B059A4E6FB835489B0"),
			(TEXT_URL + "Cangjie5_TC.json", "Cangjie5_TC.json", 1606311, "17D8D0230A8A495BE2823167FF0F943A990A629E12500521D392E822E2051CDE"),
			(TEXT_URL + "japanese_readings.tsv", "japanese_readings.tsv", 13457110, "1C784D4E4BBFBEFDB92722E9EDE06D94BA1D097673C9D0996F35147055812C72"),
			(TEXT_URL + "russian_stress.tsv", "russian_stress.tsv", 2168548, "506327DFF0FAE12281A4D3BE097E6177295C86F00E66AEDD5A6D82D8970C5F8A"),
			(TEXT_URL + "chinese_words.txt", "chinese_words.txt", 3351255, "F578DEC72631C2EC4B4836587567B9390441F9E4BBB5F469C6C4B869BE0205DB"),
			(TEXT_URL + "THIRD_PARTY_NOTICES.md", "THIRD_PARTY_NOTICES.md", 2310, "8BABAAEB194EB4819313216926C58AAB1A7AFFBB7527D3F77433BEF6686B4AE4"),
			(TEXT_URL + "licenses/jieba-MIT.txt", "licenses/jieba-MIT.txt", 1094, "901D4EA24B62B5D6AB28E0E359EA7D8407A72EB876605EC5F20591267FB0D136"),
			(TEXT_URL + "licenses/UniDic-BSD-3-Clause.txt", "licenses/UniDic-BSD-3-Clause.txt", 1545, "1A64915534F223C139F4BFD2A221DC2D7C049521EADF17BC7017987E64878287"),
			(TEXT_URL + "licenses/stressonnx-Apache-2.0.txt", "licenses/stressonnx-Apache-2.0.txt", 11548, "DE186A8114D2ED4EE19A69DC67DEA96F56045C21FD911524DA27192745C4D3C2"),
			(VOICES_URL + "cmu-arctic-bdl-male-us-english-reference.wav", "male.wav", 347368, "765F6F54AB8DAF37624E35DC61007611CC155EBF1B1F0ECFE19443EE8C458EEA"),
			(VOICES_URL + "cmu-arctic-slt-female-us-english-reference.wav", "female.wav", 345448, "02745DA2DD30227E1055C0EBA8932C5FBCC82779334142185A7A3F235D14F949"),
			(VOICES_URL + "COPYING", "CMU-ARCTIC-COPYING", 2285, "469ADC0262E10D84FB9658FA6181C883586415B5692F6BFBC2FDE65DFC63F5C5")
		];

		private readonly string _root;
		private readonly string[] _oldRoots;
		private readonly string _marker;
		internal string ModelDirectory { get; }

		internal ChatterboxInstallation() : this(Path.Combine(ChatterboxCudaInstallation.ChatterboxDirectory, "MultilingualV3"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TextNarrator"))
		{
		}

		internal ChatterboxInstallation(string root) : this(root, Path.GetDirectoryName(Path.GetFullPath(root))!)
		{
		}

		private ChatterboxInstallation(string root, string legacyParent)
		{
			_root = Path.GetFullPath(root);
			_oldRoots = [Path.Combine(legacyParent, "ChatterboxMultilingual"), Path.Combine(legacyParent, "ChatterboxNano")];
			_marker = Path.Combine(_root, "ready-onnx-v3");
			ModelDirectory = Path.Combine(_root, "models");
		}

		internal bool HasFiles => Directory.Exists(_root) || Directory.Exists(_oldRoots[0]) || Directory.Exists(_oldRoots[1]);

		internal bool IsInstalled
		{
			get
			{
				if (!File.Exists(_marker))
				{
					return false;
				}

				foreach ((string _, string name, long length, string _) in _assets)
				{
					FileInfo file = new FileInfo(Path.Combine(ModelDirectory, name));
					if (!file.Exists || file.Length != length)
					{
						return false;
					}
				}

				return true;
			}
		}

		internal FileStream OpenInstallationLock(bool exclusive)
		{
			return OpenInstallationLock(_root, exclusive);
		}

		private static FileStream OpenInstallationLock(string root, bool exclusive)
		{
			string path = root + ".lock";
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				return new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read, exclusive ? FileShare.None : FileShare.Read);
			}
			catch (IOException ex)
			{
				throw new IOException("Chatterbox files are unavailable or busy. Close other TextNarrator windows and try again.", ex);
			}
		}

		internal async Task InstallAsync(IProgress<ChatterboxProgress> progress, CancellationToken token)
		{
			if (RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
			{
				throw new PlatformNotSupportedException("Chatterbox Multilingual requires the x64 build of TextNarrator on x64 Windows.");
			}

			token.ThrowIfCancellationRequested();
			using FileStream lease = OpenInstallationLock(true);
			if (IsInstalled)
			{
				return;
			}

			RemoveFiles(_root);
			if (new DriveInfo(Path.GetPathRoot(_root)!).AvailableFreeSpace < 2_000_000_000)
			{
				throw new IOException("Chatterbox Multilingual setup requires 2 GB of free disk space.");
			}

			try
			{
				const string DOWNLOAD_STATUS = "Downloading the shared ONNX voice model…";
				long total = 0;
				foreach ((string _, string _, long length, string _) in _assets)
				{
					total += length;
				}

				long completed = 0;
				progress.Report(new ChatterboxProgress(DOWNLOAD_STATUS, 0));
				foreach ((string url, string name, long length, string hash) in _assets)
				{
					string path = Path.Combine(ModelDirectory, name);
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					await DownloadAsync(url, path, length, hash, bytes => progress.Report(new ChatterboxProgress(DOWNLOAD_STATUS, (int)((completed + bytes) * 100 / total))), token);
					completed += length;
				}

				using (ChatterboxLanguageDetector detector = new ChatterboxLanguageDetector())
				using (ChatterboxOnnxModel model = new ChatterboxOnnxModel(ModelDirectory))
				{
					(string Sentence, string Language, string Voice)[] samples =
					[
						("TextNarrator can read English aloud.", "en", "male.wav"),
						("Αυτή είναι μια δοκιμή στα ελληνικά.", "el", "female.wav"),
						("這是一段中文語音測試。", "zh", "male.wav")
					];
					foreach ((string sentence, string language, string voice) in samples)
					{
						token.ThrowIfCancellationRequested();
						if (detector.Detect(sentence, string.Empty) != language)
						{
							throw new InvalidDataException($"The offline language detector failed its {language} voice test.");
						}

						progress.Report(new ChatterboxProgress("Testing the voices locally…", null));
						model.Synthesize(sentence, language, Path.Combine(ModelDirectory, voice), token, message => progress.Report(new ChatterboxProgress(message, null)));
					}
				}

				token.ThrowIfCancellationRequested();
				File.WriteAllText(_marker, string.Empty);
			}
			catch
			{
				try
				{
					RemoveFiles(_root);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Debug.WriteLine(ex);
				}

				throw;
			}

			foreach (string oldRoot in _oldRoots)
			{
				try
				{
					if (Directory.Exists(oldRoot))
					{
						using FileStream oldLease = OpenInstallationLock(oldRoot, true);
						RemoveFiles(oldRoot);
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Debug.WriteLine(ex);
				}
			}
		}

		internal void Remove()
		{
			using FileStream lease = OpenInstallationLock(true);
			RemoveFiles(_root);
			foreach (string oldRoot in _oldRoots)
			{
				if (Directory.Exists(oldRoot))
				{
					using FileStream oldLease = OpenInstallationLock(oldRoot, true);
					RemoveFiles(oldRoot);
				}
			}
		}

		private static void RemoveFiles(string root)
		{
			if (!Directory.Exists(root))
			{
				return;
			}

			File.Delete(Path.Combine(root, "ready-v1"));
			DirectoryInfo python = new DirectoryInfo(Path.Combine(root, "python"));
			if (python.Exists && (python.Attributes & FileAttributes.ReparsePoint) == 0)
			{
				// uv adds a junction to the installed Python version. Unlink it before deleting its target.
				foreach (DirectoryInfo directory in python.GetDirectories())
				{
					if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
					{
						directory.Delete();
					}
				}
			}

			Directory.Delete(root, true);
		}

		internal static async Task DownloadAsync(string url, string path, long length, string expectedHash, Action<long>? progress, CancellationToken token)
		{
			await using FileStream target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
			using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			byte[] buffer = new byte[65536];
			long bytes = 0;
			int percent = -1;
			for (int attempt = 1; bytes < length; attempt++)
			{
				try
				{
					using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
					if (bytes > 0)
					{
						request.Headers.Range = new RangeHeaderValue(bytes, null);
					}

					using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
					response.EnsureSuccessStatusCode();
					if (response.StatusCode == HttpStatusCode.PartialContent)
					{
						ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
						if (range == null || range.From != bytes || range.Length != length)
						{
							throw new InvalidDataException($"Unexpected download range for {Path.GetFileName(path)}.");
						}
					}
					else
					{
						if (response.Content.Headers.ContentLength is long declaredLength && declaredLength != length)
						{
							throw new InvalidDataException($"Unexpected download length for {Path.GetFileName(path)}.");
						}

						// A server can ignore Range and send the whole file again.
						if (bytes > 0)
						{
							target.SetLength(0);
							target.Position = 0;
							hash.GetHashAndReset();
							bytes = 0;
						}
					}

					await using Stream source = await response.Content.ReadAsStreamAsync(token);
					using CancellationTokenSource readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
					while (bytes < length)
					{
						readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
						int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - bytes)), readTimeout.Token);
						readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
						if (count == 0)
						{
							throw new EndOfStreamException("The server ended the download early.");
						}

						await target.WriteAsync(buffer.AsMemory(0, count), token);
						hash.AppendData(buffer, 0, count);
						bytes += count;
						int currentPercent = (int)(bytes * 100 / length);
						if (currentPercent != percent)
						{
							percent = currentPercent;
							progress?.Invoke(bytes);
						}
					}
				}
				catch (Exception ex) when (!token.IsCancellationRequested && (ex is OperationCanceledException or IOException || ex is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }))
				{
					if (attempt == 3 || target.Position != bytes)
					{
						throw new IOException($"The download of {Path.GetFileName(path)} could not finish.\n\n{ex.Message}", ex);
					}

					await Task.Delay(TimeSpan.FromSeconds(attempt), token);
				}
			}

			if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedHash, StringComparison.Ordinal))
			{
				throw new InvalidDataException($"The download of {Path.GetFileName(path)} failed its integrity check.");
			}
		}
	}

	internal readonly record struct ChatterboxProgress(string Message, int? Percent);
}
