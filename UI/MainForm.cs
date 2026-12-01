using System.Diagnostics;

namespace TextNarrator
{
	/// <summary>
	/// Main form for the TextNarrator application.
	/// </summary>
	public sealed partial class MainForm : Form
	{
		// Core components.
		private readonly VoiceManager _voiceManager;
		private readonly PlaybackController _playbackController;
		private readonly HighlightManager _highlightManager;

		// Speech engines.
		private readonly SystemSpeechEngine _systemSpeechEngine;
		private readonly WinRtSpeechEngine _winRtSpeechEngine;
		private PiperSpeechEngine? _piperSpeechEngine; // Created on-demand due to async initialization.
		private readonly ChatterboxInstallation _chatterboxInstallation = new ChatterboxInstallation();
		private readonly ChatterboxCudaInstallation _cudaInstallation = new ChatterboxCudaInstallation();
		private ChatterboxSpeechEngine? _chatterboxSpeechEngine;

		// Current state.
		private ISpeechEngine _currentEngine;
		private string? _selectedVoice;
		private string? _voiceBeforeChatterbox;
		private ISpeechEngine? _engineBeforeChatterbox;
		private bool _restoringVoice;
		private bool _closingSpeech;
		private bool _offeredCuda;
		private string _playbackTitle = "TextNarrator";

		public MainForm()
		{
			InitializeComponent();

			// Initialize components.
			_voiceManager = new VoiceManager();
			_highlightManager = new HighlightManager(richTextBox, this);
			_playbackController = new PlaybackController(this, _highlightManager, SetPlaybackTitle);

			// Initialize speech engines.
			_systemSpeechEngine = new SystemSpeechEngine();
			_winRtSpeechEngine = new WinRtSpeechEngine();
			_currentEngine = _winRtSpeechEngine; // Default to WinRT.

			// Note: Piper engine will be created on-demand when first Piper voice is selected.
		}

		/// <summary>
		/// Form load event - initializes voices asynchronously.
		/// </summary>
		protected override void OnLoad(EventArgs e)
		{
			base.OnLoad(e);
			
			// Initialize voice selection asynchronously.
			_ = InitializeVoiceSelectionAsync();
		}

		/// <summary>
		/// Initializes voice selection dropdown asynchronously.
		/// </summary>
		private async Task InitializeVoiceSelectionAsync()
		{
			comboVoices.Items.Clear();
			comboVoices.DropDown += ComboVoices_DropDown;

			try
			{
				// Show loading indicator.
				comboVoices.Enabled = false;
				comboVoices.Items.Add("Loading voices...");
				comboVoices.SelectedIndex = 0;

				// Load voices asynchronously (includes Piper voices from HuggingFace).
				List<VoiceInfo> voices = await _voiceManager.GetAvailableVoicesAsync();

				// Clear loading indicator.
				comboVoices.Items.Clear();
				comboVoices.Enabled = true;

				// Populate voice dropdown.
				foreach (VoiceInfo voice in voices)
				{
					comboVoices.Items.Add(voice.DisplayName);
				}

				string? preferredVoice = _voiceManager.FindPreferredVoice("Piper: Alan", "Piper: Semaine", "Zira", "James");
				if (preferredVoice == null)
				{
					foreach (VoiceInfo voice in voices)
					{
						if (voice.EngineType == SpeechEngineType.WinRT || voice.EngineType == SpeechEngineType.SystemSpeech || (voice.PiperModelKey != null && PiperInstallation.IsReady(voice.PiperModelKey)))
						{
							preferredVoice = voice.DisplayName;
							break;
						}
					}
				}

				if (preferredVoice == null)
				{
					MessageBox.Show("No text-to-speech voices are installed. Select a voice to set it up.", "Voice Not Found", MessageBoxButtons.OK, MessageBoxIcon.Information);
				}
				else
				{
					comboVoices.SelectedItem = preferredVoice;
				}
			}
			catch (Exception ex)
			{
				// Clear loading state.
				comboVoices.Items.Clear();
				comboVoices.Enabled = true;

				// Show error but continue with fallback.
				MessageBox.Show($"Error loading voices: {ex.Message}\n\nFalling back to system voices only.", "Voice Loading Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);

				// Fallback: Load system voices only.
				try
				{
					using (System.Speech.Synthesis.SpeechSynthesizer systemSynth = new System.Speech.Synthesis.SpeechSynthesizer())
					{
						System.Collections.ObjectModel.ReadOnlyCollection<System.Speech.Synthesis.InstalledVoice> systemVoices = systemSynth.GetInstalledVoices();
						foreach (System.Speech.Synthesis.InstalledVoice voice in systemVoices.Where(v => v.Enabled))
						{
							comboVoices.Items.Add(voice.VoiceInfo.Name);
						}
					}

					if (comboVoices.Items.Count > 0)
					{
						comboVoices.SelectedIndex = 0;
					}
				}
				catch (Exception fallbackEx)
				{
					MessageBox.Show($"Critical error: Could not load any voices.\n\n{fallbackEx.Message}", "Initialization Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
				}
			}
		}

		/// <summary>
		/// Handles voice selection changes.
		/// </summary>
		private async void ComboVoices_SelectedIndexChanged(object? sender, EventArgs e)
		{
			if (_closingSpeech || _restoringVoice || comboVoices.SelectedIndex < 0 || comboVoices.SelectedItem == null)
			{
				return;
			}

			string selectedVoice = comboVoices.SelectedItem.ToString() ?? string.Empty;

			if (string.IsNullOrEmpty(selectedVoice))
			{
				return;
			}

			VoiceInfo? voiceInfo = _voiceManager.GetVoiceInfo(selectedVoice);
			if (voiceInfo == null)
			{
				Debug.WriteLine($"Voice not found: {selectedVoice}");
				return;
			}

			try
			{
				bool selectingChatterbox = voiceInfo.EngineType == SpeechEngineType.Chatterbox;
				if (selectingChatterbox)
				{
					if (!EnsureChatterboxInstalled())
					{
						RestoreVoiceSelection();
						return;
					}

					if (!_offeredCuda && !_cudaInstallation.IsInstalled && ChatterboxCudaInstallation.HasNvidiaDriver())
					{
						_offeredCuda = true;
						bool hasConfiguredCuda = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEXTNARRATOR_CUDA_BIN"));
						hasConfiguredCuda |= File.Exists(Path.Combine(ChatterboxCudaInstallation.ChatterboxDirectory, "chatterbox-cuda-path.txt"));
						hasConfiguredCuda |= File.Exists(Path.Combine(AppContext.BaseDirectory, "chatterbox-cuda-path.txt"));
						if (!hasConfiguredCuda)
						{
							OfferCudaDownload();
						}
					}
				}

				string voiceKey = voiceInfo.PiperModelKey ?? selectedVoice;
				if (voiceInfo.EngineType == SpeechEngineType.Piper && !EnsurePiperInstalled(voiceKey, selectedVoice))
				{
					RestoreVoiceSelection();
					return;
				}

				ISpeechEngine newEngine = CreateEngineForVoice(voiceInfo);
				newEngine.SelectVoice(voiceKey);

				bool resume = _playbackController.State.IsPlaying;
				if (selectingChatterbox && _currentEngine != newEngine)
				{
					_voiceBeforeChatterbox = _selectedVoice;
					_engineBeforeChatterbox = _currentEngine;
				}

				ChatterboxSpeechEngine? previousChatterbox = _currentEngine as ChatterboxSpeechEngine;
				bool pauseBeforeSwitch = selectingChatterbox || previousChatterbox != null || _currentEngine is PiperSpeechEngine || newEngine is PiperSpeechEngine;
				if (resume && pauseBeforeSwitch)
				{
					_playbackController.Pause();
				}

				// Commit the selection before waiting for the old worker, since Play uses this engine.
				_currentEngine = newEngine;
				_selectedVoice = selectedVoice;
				_playbackController.SetSpeechEngine(newEngine);
				if (newEngine is PiperSpeechEngine piper)
				{
					_piperSpeechEngine?.Dispose();
					_piperSpeechEngine = piper;
				}
				if (newEngine is ChatterboxSpeechEngine chatterbox)
				{
					chatterbox.StartPreparing();
				}

				if (previousChatterbox != null && previousChatterbox != newEngine)
				{
					comboVoices.Enabled = false;
					await previousChatterbox.ReleaseAsync();
					if (_closingSpeech || IsDisposed)
					{
						return;
					}
				}

				// Restore UI state.
				if (_currentEngine is ChatterboxSpeechEngine && !_playbackController.State.IsStopped)
				{
					RefreshWindowTitle();
				}
				else
				{
					SetPlaybackTitle("TextNarrator");
				}
				Cursor = Cursors.Default;
				comboVoices.Enabled = true;

				// If currently playing, pause and resume with new voice.
				if (resume)
				{
					if (!pauseBeforeSwitch)
					{
						_playbackController.Pause();
					}

					await Task.Delay(200);
					if (!_closingSpeech && !IsDisposed && _currentEngine == newEngine && _playbackController.State.IsPaused)
					{
						await _playbackController.PlayAsync(richTextBox.Text ?? string.Empty);
					}
				}
			}
			catch (Exception ex)
			{
				if (IsDisposed)
				{
					return;
				}

				// Restore UI state.
				if (_currentEngine is ChatterboxSpeechEngine && !_playbackController.State.IsStopped)
				{
					RefreshWindowTitle();
				}
				else
				{
					SetPlaybackTitle("TextNarrator");
				}
				Cursor = Cursors.Default;
				comboVoices.Enabled = true;

				if (voiceInfo.EngineType is SpeechEngineType.Chatterbox or SpeechEngineType.Piper || _currentEngine is ChatterboxSpeechEngine || _selectedVoice == selectedVoice)
				{
					RestoreVoiceSelection();
					MessageBox.Show(this, ex.Message, "Voice Selection Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
					return;
				}

				MessageBox.Show($"Error selecting voice '{selectedVoice}': {ex.Message}\n\nFalling back to previous voice.", "Voice Selection Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);

				// Fall back to system speech engine.
				_currentEngine = _systemSpeechEngine;
				_playbackController.SetSpeechEngine(_currentEngine);
			}
		}

		/// <summary>
		/// Creates the appropriate speech engine based on voice type.
		/// </summary>
		private ISpeechEngine CreateEngineForVoice(VoiceInfo voiceInfo)
		{
			switch (voiceInfo.EngineType)
			{
				case SpeechEngineType.Piper:
					return new PiperSpeechEngine();

				case SpeechEngineType.WinRT:
					return _winRtSpeechEngine;

				case SpeechEngineType.Chatterbox:
				{
					if (_chatterboxSpeechEngine == null)
					{
						_chatterboxSpeechEngine = new ChatterboxSpeechEngine(_chatterboxInstallation);
						_chatterboxSpeechEngine.TitleStatusChanged += ChatterboxTitleStatusChanged;
					}

					return _chatterboxSpeechEngine;
				}

				case SpeechEngineType.SystemSpeech:
				default:
					return _systemSpeechEngine;
			}
		}

		private void SetPlaybackTitle(string title)
		{
			_playbackTitle = title;
			RefreshWindowTitle();
		}

		private void ChatterboxTitleStatusChanged()
		{
			if (!IsHandleCreated)
			{
				return;
			}

			try
			{
				BeginInvoke(() =>
				{
					if (Equals(comboVoices.SelectedItem, _selectedVoice))
					{
						RefreshWindowTitle();
					}
				});
			}
			catch (InvalidOperationException) when (!IsHandleCreated)
			{
			}
		}

		private void RefreshWindowTitle()
		{
			if (_closingSpeech || IsDisposed || Disposing)
			{
				return;
			}

			string? status = (_currentEngine as ChatterboxSpeechEngine)?.TitleStatus;
			if (string.IsNullOrEmpty(status))
			{
				Text = _playbackTitle;
			}
			else
			{
				Text = $"{_playbackTitle} - {status}";
			}
		}

		private bool EnsurePiperInstalled(string key, string voice)
		{
			if (PiperInstallation.IsReady(key))
			{
				return true;
			}

			string files = PiperInstallation.FindEngine() == null ? "the Piper engine" : string.Empty;
			if (PiperInstallation.FindModel(key) == null)
			{
				files = files.Length == 0 ? "the voice files" : files + " and the voice files";
			}

			TaskDialogButton download = new TaskDialogButton("&Download");
			TaskDialogPage consent = new TaskDialogPage
			{
				Caption = "Piper Voice",
				Heading = $"Set up {voice}?",
				Text = $"Download {files} into the Piper folder beside TextNarrator.exe. The voice works offline after setup.",
				Buttons = { download, TaskDialogButton.Cancel },
				DefaultButton = TaskDialogButton.Cancel,
				AllowCancel = true
			};
			if (TaskDialog.ShowDialog(this, consent) != download)
			{
				return false;
			}

			using ChatterboxSetupDialog setup = new ChatterboxSetupDialog("Piper Voice", (progress, token) => PiperInstallation.InstallAsync(key, progress, token));
			if (setup.ShowDialog(this) == DialogResult.OK)
			{
				return true;
			}

			if (setup.SetupError != null)
			{
				MessageBox.Show(this, setup.SetupError.Message, "Piper Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}

			return false;
		}

		private bool EnsureChatterboxInstalled()
		{
			if (_chatterboxInstallation.IsInstalled)
			{
				return true;
			}

			TaskDialogButton download = new TaskDialogButton("&Download");
			TaskDialogPage consent = new TaskDialogPage
			{
				Caption = "Chatterbox Multilingual",
				Heading = "Download Chatterbox Multilingual?",
				Text = "The male and female voices share about 1.6 GB of ONNX model files. Setup saves them in Chatterbox beside TextNarrator.exe and requires 2 GB of free disk space. Language detection and narration run offline after setup. Setup removes older Chatterbox downloads once the new model is ready.",
				Buttons = { download, TaskDialogButton.Cancel },
				DefaultButton = TaskDialogButton.Cancel,
				AllowCancel = true
			};
			if (TaskDialog.ShowDialog(this, consent) != download)
			{
				return false;
			}

			using ChatterboxSetupDialog setup = new ChatterboxSetupDialog(_chatterboxInstallation);
			if (setup.ShowDialog(this) == DialogResult.OK)
			{
				return true;
			}

			if (setup.SetupError != null)
			{
				MessageBox.Show(this, setup.SetupError.Message, "Chatterbox Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}

			return false;
		}

		private void RestoreVoiceSelection()
		{
			_restoringVoice = true;
			try
			{
				comboVoices.SelectedIndex = _selectedVoice == null ? -1 : comboVoices.Items.IndexOf(_selectedVoice);
			}
			finally
			{
				_restoringVoice = false;
			}
		}

		private async void RemoveChatterbox_Click(object? sender, EventArgs e)
		{
			if (MessageBox.Show(this, "Remove the downloaded Chatterbox models, voice files and any older installations?", "Remove Chatterbox Downloads", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
			{
				return;
			}

			comboVoices.Enabled = false;
			menuFile.Enabled = false;
			UseWaitCursor = true;
			try
			{
				if (_currentEngine is ChatterboxSpeechEngine)
				{
					_playbackController.Stop();
					_currentEngine = _engineBeforeChatterbox ?? _winRtSpeechEngine;
					_playbackController.SetSpeechEngine(_currentEngine);
					_selectedVoice = _voiceBeforeChatterbox;
					RestoreVoiceSelection();
					SetPlaybackTitle("TextNarrator");
				}

				if (_chatterboxSpeechEngine != null)
				{
					await _chatterboxSpeechEngine.ReleaseAsync();
				}

				await Task.Run(_chatterboxInstallation.Remove);
			}
			catch (Exception ex)
			{
				if (!IsDisposed)
				{
					MessageBox.Show(this, ex.Message, "Chatterbox Removal Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
				}
			}
			finally
			{
				if (!IsDisposed)
				{
					comboVoices.Enabled = true;
					menuFile.Enabled = true;
					UseWaitCursor = false;
				}
			}
		}

		private bool OfferCudaDownload()
		{
			TaskDialogButton download = new TaskDialogButton("&Download");
			TaskDialogPage consent = new TaskDialogPage
			{
				Caption = "Chatterbox GPU Support",
				Heading = "Download NVIDIA CUDA libraries?",
				Text = "Chatterbox can use your NVIDIA GPU with a separate download of about 1.52 GB. Setup saves the libraries in Chatterbox beside TextNarrator.exe and needs 3 GB of free space. You can continue without this download.",
				Buttons = { download, TaskDialogButton.Cancel },
				DefaultButton = TaskDialogButton.Cancel,
				AllowCancel = true
			};
			if (TaskDialog.ShowDialog(this, consent) != download)
			{
				return false;
			}

			using ChatterboxSetupDialog setup = new ChatterboxSetupDialog("Chatterbox GPU Support", _cudaInstallation.InstallAsync);
			if (setup.ShowDialog(this) == DialogResult.OK)
			{
				return true;
			}

			if (setup.SetupError != null)
			{
				MessageBox.Show(this, setup.SetupError.Message, "Chatterbox GPU Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}

			return false;
		}

		private void DownloadChatterboxCuda_Click(object? sender, EventArgs e)
		{
			_offeredCuda = true;
			if (OfferCudaDownload())
			{
				MessageBox.Show(this, "The NVIDIA libraries are saved in Chatterbox. Reopen TextNarrator to use them.", "Chatterbox GPU Support", MessageBoxButtons.OK, MessageBoxIcon.Information);
			}
		}

		private void MenuFile_DropDownOpening(object? sender, EventArgs e)
		{
			menuFileRemoveChatterbox.Enabled = comboVoices.Enabled && _chatterboxInstallation.HasFiles;
			menuFileDownloadChatterboxCuda.Enabled = comboVoices.Enabled && !_cudaInstallation.IsInstalled && ChatterboxCudaInstallation.HasNvidiaDriver();
		}

		/// <summary>
		/// Handles dropdown opening - pauses playback.
		/// </summary>
		private void ComboVoices_DropDown(object? sender, EventArgs e)
		{
			try
			{
				if (_currentEngine.IsSpeaking)
				{
					_playbackController.Pause();
				}
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"Error pausing on dropdown: {ex.Message}");
			}
		}

		/// <summary>
		/// Handles play button click.
		/// </summary>
		private async void btnPlay_Click(object? sender, EventArgs e)
		{
			try
			{
				_playbackController.SetSpeechEngine(_currentEngine);
				await _playbackController.PlayAsync(richTextBox.Text ?? string.Empty);
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error during playback: {ex.Message}", "Playback Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		/// <summary>
		/// Handles pause button click.
		/// </summary>
		private void btnPause_Click(object? sender, EventArgs e)
		{
			try
			{
				_playbackController.Pause();
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error pausing playback: {ex.Message}", "Pause Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		/// <summary>
		/// Handles File -> Open menu click.
		/// </summary>
		private void menuFileOpen_Click(object? sender, EventArgs e)
		{
			using OpenFileDialog dialog = new OpenFileDialog();
			dialog.Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*";
			if (dialog.ShowDialog(this) == DialogResult.OK)
			{
				LoadTextFile(dialog.FileName);
			}
		}

		/// <summary>
		/// Handles File -> Exit menu click.
		/// </summary>
		private void menuFileExit_Click(object? sender, EventArgs e)
		{
			Close();
		}

		/// <summary>
		/// Accepts file drops over the text box.
		/// </summary>
		private void richTextBox_DragEnter(object? sender, DragEventArgs e)
		{
			if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
			{
				e.Effect = DragDropEffects.Copy;
			}
			else
			{
				e.Effect = DragDropEffects.None;
			}
		}

		/// <summary>
		/// Loads the first dropped file into the text box.
		/// </summary>
		private void richTextBox_DragDrop(object? sender, DragEventArgs e)
		{
			string[]? files = e.Data?.GetData(DataFormats.FileDrop) as string[];
			if (files != null && files.Length > 0)
			{
				LoadTextFile(files[0]);
			}
		}

		/// <summary>
		/// Stops playback and replaces the text box content with the file content.
		/// </summary>
		private void LoadTextFile(string path)
		{
			try
			{
				_playbackController.Stop();
				richTextBox.Text = File.ReadAllText(path);
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error loading file: {ex.Message}", "Open Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		/// <summary>
		/// Handles stop button click.
		/// </summary>
		private void btnStop_Click(object? sender, EventArgs e)
		{
			try
			{
				_playbackController.Stop();
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error stopping playback: {ex.Message}", "Stop Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		/// <summary>
		/// Handles restart button click.
		/// </summary>
		private async void btnRestart_Click(object? sender, EventArgs e)
		{
			try
			{
				await _playbackController.RestartAsync(richTextBox.Text ?? string.Empty);
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error restarting playback: {ex.Message}", "Restart Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		/// <summary>
		/// Stops playback and releases the speech engines before closing.
		/// </summary>
		protected override async void OnFormClosing(FormClosingEventArgs e)
		{
			if (_closingSpeech)
			{
				e.Cancel = true;
				return;
			}

			if (_chatterboxSpeechEngine != null && e.CloseReason == CloseReason.UserClosing)
			{
				e.Cancel = true;
				_closingSpeech = true;
				Enabled = false;
				ChatterboxSpeechEngine engine = _chatterboxSpeechEngine;
				_chatterboxSpeechEngine = null;
				try
				{
					_playbackController.Stop();
					await Task.Run(engine.Dispose);
				}
				catch (Exception ex)
				{
					Debug.WriteLine(ex);
				}
				finally
				{
					_closingSpeech = false;
					BeginInvoke(Close);
				}

				return;
			}

			_piperSpeechEngine?.Dispose();
			_chatterboxSpeechEngine?.Dispose();
			
			base.OnFormClosing(e);
		}
	}
}
