namespace TextNarrator
{
	internal sealed class ChatterboxSetupDialog : Form
	{
		private readonly Func<IProgress<ChatterboxProgress>, CancellationToken, Task> _install;
		private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
		private readonly Label _status = new Label { AutoSize = true };
		private readonly ProgressBar _progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };
		private readonly Button _cancel = new Button { Text = "Cancel", AutoSize = true, Anchor = AnchorStyles.Right };
		private bool _finished;

		internal ChatterboxSetupDialog(ChatterboxInstallation installation) : this("Chatterbox Multilingual", installation.InstallAsync)
		{
		}

		internal ChatterboxSetupDialog(string component, Func<IProgress<ChatterboxProgress>, CancellationToken, Task> install)
		{
			_install = install;
			Text = $"Installing {component}";
			_status.Text = $"Preparing {component}…";
			AutoScaleMode = AutoScaleMode.Font;
			ClientSize = new Size(420, 120);
			FormBorderStyle = FormBorderStyle.FixedDialog;
			StartPosition = FormStartPosition.CenterParent;
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;

			TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 3 };
			layout.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
			layout.RowStyles.Add(new RowStyle(SizeType.Percent, 28));
			layout.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
			layout.Controls.Add(_status, 0, 0);
			layout.Controls.Add(_progress, 0, 1);
			layout.Controls.Add(_cancel, 0, 2);
			Controls.Add(layout);
			CancelButton = _cancel;
			_cancel.DialogResult = DialogResult.None;
			_cancel.Click += (_, _) => CancelSetup();
		}

		internal Exception? SetupError { get; private set; }

		protected override async void OnShown(EventArgs e)
		{
			base.OnShown(e);
			Progress<ChatterboxProgress> progress = new Progress<ChatterboxProgress>(update =>
			{
				if (_finished || _cancellation.IsCancellationRequested)
				{
					return;
				}

				if (update.Percent is int percent)
				{
					_status.Text = $"{update.Message} {percent}%";
					_progress.Style = ProgressBarStyle.Continuous;
					_progress.Value = percent;
				}
				else
				{
					_status.Text = update.Message;
					_progress.Style = ProgressBarStyle.Marquee;
				}
			});

			DialogResult result = DialogResult.Cancel;
			CancellationToken token = _cancellation.Token;
			try
			{
				await Task.Run(() => _install(progress, token));
				token.ThrowIfCancellationRequested();
				result = DialogResult.OK;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
			}
			catch (Exception ex)
			{
				SetupError = ex;
			}
			finally
			{
				_finished = true;
				_cancellation.Dispose();
				DialogResult = result;
				Close();
			}
		}

		protected override void OnFormClosing(FormClosingEventArgs e)
		{
			base.OnFormClosing(e);
			if (!_finished)
			{
				e.Cancel = true;
				CancelSetup();
			}
		}

		private void CancelSetup()
		{
			if (_finished || _cancellation.IsCancellationRequested)
			{
				return;
			}

			_status.Text = "Cancelling setup…";
			_cancel.Enabled = false;
			_cancellation.Cancel();
		}
	}
}
