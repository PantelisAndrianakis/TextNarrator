using System.Diagnostics;
using System.IO.Compression;

namespace TextNarrator
{
	internal static class PiperInstallation
	{
		private const string ENGINE_URL = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";
		private const long ENGINE_LENGTH = 22477236;
		private const string ENGINE_HASH = "F3C58906402B24F3A96D92145F58ACBA6D86C9B5DB896D207F78DC80811EFCEA";
		private const string MODEL_URL = "https://huggingface.co/rhasspy/piper-voices/resolve/v1.0.0/";
		private static readonly string _root = Path.Combine(AppContext.BaseDirectory, "Piper");
		private static readonly string _runtime = Path.Combine(_root, "runtime");
		private static readonly string _models = Path.Combine(_root, "models");
		internal static readonly string[] ModelDirectories = [_models, Path.Combine(AppContext.BaseDirectory, "models")];
		internal static readonly (string Key, string Path, long ModelSize, string ModelHash, long ConfigSize, string ConfigHash)[] DownloadableVoices =
		[
			("en_GB-alan-medium", "en/en_GB/alan/medium", 63201294, "0A309668932205E762801F1EFC2736CD4B0120329622ADF62BE09E56339D3330", 4888, "C0F0D124E5895C00E7C03B35DCC8287F319A6998A365B182DEB5C8E752EE8C1E"),
			("en_GB-semaine-medium", "en/en_GB/semaine/medium", 76737711, "D6DAB6F3B92DB43EA3F78C7F20DC8EADB47A1F15D8A1C9D451CF3CCD201A2F66", 5076, "6425DCB878684043B77D772B173AE006D86A583B110303EDDA48B8438ECEE5EE"),
			("en_US-amy-medium", "en/en_US/amy/medium", 63201294, "B3A6E47B57B8C7FBE6A0CE2518161A50F59A9CDD8A50835C02CB02BDD6206C18", 4882, "95A23EB4D42909D38DF73BB9AC7F45F597DBFCDE2D1BF9526FDEAF5466977D77"),
			("en_US-joe-medium", "en/en_US/joe/medium", 63201294, "58AFCE0321B8D9C46D7CDF9C16500CC55A793B4220212DBA6B70FB788B3BAF06", 4794, "3D6D5410B3795CB1950595247EF8F06190719E6FDBFA3A2356D8EC368E1AAD33"),
			("en_US-kusal-medium", "en/en_US/kusal/medium", 63201294, "438AE25BB305B2A7F6D632327D6102DF25011F793E8222FA9DB876E7321DF8F3", 4884, "DDD3C4DFD8B4F568150C934FB94912DD788D44DB87F4F0A328C469D7A6761F41"),
			("en_US-libritts-high", "en/en_US/libritts/high", 136673811, "9127A559E11603F10B366D1A20AC7426826081DBC521DE4C2420C57728D73F0F", 20163, "2EFDC6D7F954588B8180132CBD9B8001933FDD00932C92BC92FD0D2028A9EB3D"),
			("en_US-ljspeech-high", "en/en_US/ljspeech/high", 114199011, "5D4F08BA6A2A48C44592EED3CE56BF85E9DE3DD4E20DF90541AE68A8310C029A", 4970, "7E1F4634AF596D83CCA997FB7A931BA80B70F8A316A2655EE69C55365E0ACE14"),
			("en_US-ryan-high", "en/en_US/ryan/high", 120786792, "B3990D7606E183EC8DBFBA70A4607074F162DE1A0C412E0180D1FF60BB154ECA", 4166, "C6D3B98F08315CB4BEBF0D49D50FC4FF491B503C64B940CD3D5CA28543B48011"),
		];

		internal static string? FindEngine()
		{
			foreach (string directory in new[] { _runtime, _root })
			{
				string path = Path.Combine(directory, "piper.exe");
				if (File.Exists(path) && File.Exists(Path.Combine(directory, "espeak-ng-data", "phontab")))
				{
					return path;
				}
			}

			return null;
		}

		internal static string? FindModel(string key)
		{
			if (string.IsNullOrWhiteSpace(key) || Path.GetFileName(key) != key || key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
			{
				return null;
			}

			foreach (string directory in ModelDirectories)
			{
				string path = Path.Combine(directory, key + ".onnx");
				FileInfo model = new FileInfo(path);
				FileInfo config = new FileInfo(path + ".json");
				if (model.Exists && config.Exists && model.Length > 0 && config.Length > 0)
				{
					return path;
				}
			}

			return null;
		}

		internal static bool IsReady(string key)
		{
			return FindEngine() != null && FindModel(key) != null;
		}

		internal static async Task InstallAsync(string key, IProgress<ChatterboxProgress> progress, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			Directory.CreateDirectory(_root);
			using FileStream lease = new FileStream(Path.Combine(_root, "setup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			bool installEngine = FindEngine() == null;
			bool installModel = FindModel(key) == null;
			if (!installEngine && !installModel)
			{
				return;
			}

			if (installEngine && Directory.Exists(_runtime))
			{
				throw new IOException("Piper/runtime is incomplete. Move that folder aside and retry setup.");
			}

			(string Key, string Path, long ModelSize, string ModelHash, long ConfigSize, string ConfigHash) voice = (string.Empty, string.Empty, 0, string.Empty, 0, string.Empty);
			if (installModel)
			{
				foreach ((string Key, string Path, long ModelSize, string ModelHash, long ConfigSize, string ConfigHash) available in DownloadableVoices)
				{
					if (available.Key == key)
					{
						voice = available;
						break;
					}
				}

				if (voice.Key.Length == 0)
				{
					throw new InvalidOperationException("This Piper voice is not available for download.");
				}
			}

			string stage = Path.Combine(_root, ".setup-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(stage);
			try
			{
				long total = (installEngine ? ENGINE_LENGTH : 0) + voice.ModelSize + voice.ConfigSize;
				long completed = 0;
				string extracted = Path.Combine(stage, "piper");
				if (installEngine)
				{
					string archive = Path.Combine(stage, "piper.zip");
					await ChatterboxInstallation.DownloadAsync(ENGINE_URL, archive, ENGINE_LENGTH, ENGINE_HASH, bytes => progress.Report(new ChatterboxProgress("Downloading the Piper engine…", (int)(bytes * 100 / total))), token);
					completed = ENGINE_LENGTH;
					progress.Report(new ChatterboxProgress("Extracting the Piper engine…", null));
					token.ThrowIfCancellationRequested();
					ZipFile.ExtractToDirectory(archive, stage);
					if (!File.Exists(Path.Combine(extracted, "piper.exe")) || !File.Exists(Path.Combine(extracted, "espeak-ng-data", "phontab")))
					{
						throw new InvalidDataException("The Piper archive is incomplete.");
					}
				}

				string file = key + ".onnx";
				string stagedModel = Path.Combine(stage, file);
				if (installModel)
				{
					string url = MODEL_URL + voice.Path + "/" + file;
					await ChatterboxInstallation.DownloadAsync(url, stagedModel, voice.ModelSize, voice.ModelHash, bytes => progress.Report(new ChatterboxProgress("Downloading the Piper voice…", (int)((completed + bytes) * 100 / total))), token);
					completed += voice.ModelSize;
					await ChatterboxInstallation.DownloadAsync(url + ".json", stagedModel + ".json", voice.ConfigSize, voice.ConfigHash, bytes => progress.Report(new ChatterboxProgress("Downloading the voice settings…", (int)((completed + bytes) * 100 / total))), token);
				}

				token.ThrowIfCancellationRequested();
				if (installEngine)
				{
					Directory.Move(extracted, _runtime);
				}

				if (installModel)
				{
					Directory.CreateDirectory(_models);
					string destination = Path.Combine(_models, file);
					FileInfo previousModel = new FileInfo(destination);
					if (previousModel.Exists && previousModel.Length > 0)
					{
						// Replace the orphan model before making its settings available.
						File.Move(stagedModel, destination, true);
						File.Move(stagedModel + ".json", destination + ".json", true);
					}
					else
					{
						File.Move(stagedModel + ".json", destination + ".json", true);
						File.Move(stagedModel, destination, true);
					}
				}
			}
			finally
			{
				try
				{
					Directory.Delete(stage, true);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					Debug.WriteLine(exception);
				}
			}
		}
	}
}
