using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace TextNarrator
{
	internal sealed class ChatterboxCudaInstallation
	{
		private const string PACKAGES_URL = "https://files.pythonhosted.org/packages/";
		internal const long DOWNLOAD_BYTES = 1518588924;
		private static readonly (string Package, string Url, long Length, string Hash, (string Name, long Length)[] Libraries)[] _archives =
		[
			("cuda_runtime", PACKAGES_URL + "59/df/e7c3a360be4f7b93cee39271b792669baeb3846c58a4df6dfcf187a7ffab/nvidia_cuda_runtime_cu12-12.9.79-py3-none-win_amd64.whl", 3591604, "8E018AF8FA02363876860388BD10CCB89EB9AB8FB0AA749AAF58430A9F7C4891", [("cudart64_12.dll", 583680)]),
			("cublas", PACKAGES_URL + "20/e2/fc9a0e985249d873150276d5afb02e39a66817fedbf1a385724393e505ed/nvidia_cublas_cu12-12.9.2.10-py3-none-win_amd64.whl", 553162896, "623F43027D40D44CEADF0043F002BD25CF353E8F13CE90B9A87057019F560661", [("cublas64_12.dll", 102518272), ("cublasLt64_12.dll", 668673536)]),
			("cudnn", PACKAGES_URL + "3d/90/0bd6e586701b3a890fd38aa71c387dab4883d619d6e5ad912ccbd05bfd67/nvidia_cudnn_cu12-9.10.2.21-py3-none-win_amd64.whl", 692992268, "C6288DE7D63E6CF62988F0923F96DC339CEA362DECB1BF5B3141883392A7D65E", [("cudnn64_9.dll", 266288), ("cudnn_adv64_9.dll", 282445872), ("cudnn_cnn64_9.dll", 4618272), ("cudnn_engines_precompiled64_9.dll", 513926688), ("cudnn_engines_runtime_compiled64_9.dll", 20201008), ("cudnn_graph64_9.dll", 2420256), ("cudnn_heuristic64_9.dll", 56823328), ("cudnn_ops64_9.dll", 126508576)]),
			("cufft", PACKAGES_URL + "20/ee/29955203338515b940bd4f60ffdbc073428f25ef9bfbce44c9a066aedc5c/nvidia_cufft_cu12-11.4.1.4-py3-none-win_amd64.whl", 200067309, "8E5BFAAC795E93F80611F807D42844E8E27E340E0CDE270DCB6C65386D795B80", [("cufft64_11.dll", 287136768)]),
			("curand", PACKAGES_URL + "e5/98/1bd66fd09cbe1a5920cb36ba87029d511db7cca93979e635fd431ad3b6c0/nvidia_curand_cu12-10.3.10.19-py3-none-win_amd64.whl", 68774847, "E8129E6AC40DC123BD948E33D3E11B4AA617D87A583FA2F21B3210E90C743CDE", [("curand64_10.dll", 79197696)])
		];

		internal static string ChatterboxDirectory => Path.Combine(AppContext.BaseDirectory, "Chatterbox");
		private readonly string _directory;
		internal string BinDirectory { get; }

		internal ChatterboxCudaInstallation() : this(ChatterboxDirectory)
		{
		}

		internal ChatterboxCudaInstallation(string chatterboxDirectory)
		{
			_directory = Path.Combine(Path.GetFullPath(chatterboxDirectory), "Cuda");
			BinDirectory = Path.Combine(_directory, "bin");
		}

		internal bool IsInstalled
		{
			get
			{
				if (!File.Exists(Path.Combine(_directory, "ready-cuda12")))
				{
					return false;
				}

				foreach ((string _, string _, long _, string _, (string Name, long Length)[] libraries) in _archives)
				{
					foreach ((string library, long expectedLength) in libraries)
					{
						FileInfo dll = new FileInfo(Path.Combine(BinDirectory, library));
						if (!dll.Exists || dll.Length != expectedLength)
						{
							return false;
						}
					}
				}

				return true;
			}
		}

		internal static bool HasNvidiaDriver()
		{
			if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
			{
				return false;
			}

			if (!NativeLibrary.TryLoad("nvcuda.dll", typeof(ChatterboxCudaInstallation).Assembly, DllImportSearchPath.System32, out nint driver))
			{
				return false;
			}

			NativeLibrary.Free(driver);
			return true;
		}

		internal async Task InstallAsync(IProgress<ChatterboxProgress> progress, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			string parent = Path.GetDirectoryName(_directory)!;
			Directory.CreateDirectory(parent);
			using FileStream lease = new FileStream(_directory + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			if (IsInstalled)
			{
				return;
			}

			if (Directory.Exists(_directory))
			{
				throw new IOException("The local Chatterbox CUDA folder is incomplete. Close TextNarrator and move that folder aside before trying again.");
			}

			if (new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace < 3_000_000_000)
			{
				throw new IOException("Chatterbox CUDA setup needs 3 GB of free disk space.");
			}

			string stage = Path.Combine(parent, ".cuda-" + Guid.NewGuid().ToString("N"));
			try
			{
				string bin = Path.Combine(stage, "bin");
				Directory.CreateDirectory(bin);
				long complete = 0;
				foreach ((string package, string url, long length, string hash, (string Name, long Length)[] libraries) in _archives)
				{
					string download = Path.Combine(stage, package + ".zip");
					await ChatterboxInstallation.DownloadAsync(url, download, length, hash, bytes => progress.Report(new ChatterboxProgress("Downloading NVIDIA CUDA libraries…", (int)((complete + bytes) * 100 / DOWNLOAD_BYTES))), token);
					complete += length;
					progress.Report(new ChatterboxProgress("Extracting verified NVIDIA libraries…", null));
					using (ZipArchive archive = ZipFile.OpenRead(download))
					{
						foreach ((string library, long expectedLength) in libraries)
						{
							ZipArchiveEntry? dll = null;
							foreach (ZipArchiveEntry entry in archive.Entries)
							{
								if (entry.FullName.EndsWith("/bin/" + library, StringComparison.OrdinalIgnoreCase))
								{
									dll = entry;
									break;
								}
							}

							if (dll == null || dll.Length != expectedLength)
							{
								throw new InvalidDataException($"NVIDIA archive is missing {library}.");
							}

							token.ThrowIfCancellationRequested();
							await using Stream source = dll.Open();
							await using FileStream destination = new FileStream(Path.Combine(bin, library), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
							await source.CopyToAsync(destination, token);
						}

						foreach (ZipArchiveEntry entry in archive.Entries)
						{
							if (entry.Name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) && entry.Length is > 0 and < 1_000_000)
							{
								string licenses = Path.Combine(stage, "licenses", package);
								Directory.CreateDirectory(licenses);
								entry.ExtractToFile(Path.Combine(licenses, entry.Name), true);
							}
						}
					}

					File.Delete(download);
				}

				token.ThrowIfCancellationRequested();
				File.WriteAllText(Path.Combine(stage, "ready-cuda12"), string.Empty);
				Directory.Move(stage, _directory);
			}
			finally
			{
				if (Directory.Exists(stage))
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
}
