using Panlingo.LanguageIdentification.Lingua;

namespace TextNarrator
{
	internal sealed class ChatterboxLanguageDetector : IDisposable
	{
		private readonly LinguaDetector _detector;
		private string _document = string.Empty;
		private string? _documentLanguage;

		internal ChatterboxLanguageDetector()
		{
			using LinguaDetectorBuilder builder = LinguaDetectorBuilder.FromLanguages(
			[
				LinguaLanguage.Arabic, LinguaLanguage.Bokmal, LinguaLanguage.Chinese, LinguaLanguage.Danish,
				LinguaLanguage.Dutch, LinguaLanguage.English, LinguaLanguage.Finnish, LinguaLanguage.French,
				LinguaLanguage.German, LinguaLanguage.Greek, LinguaLanguage.Hebrew, LinguaLanguage.Hindi,
				LinguaLanguage.Italian, LinguaLanguage.Japanese, LinguaLanguage.Korean, LinguaLanguage.Malay,
				LinguaLanguage.Nynorsk, LinguaLanguage.Polish, LinguaLanguage.Portuguese, LinguaLanguage.Russian,
				LinguaLanguage.Spanish, LinguaLanguage.Swahili, LinguaLanguage.Swedish, LinguaLanguage.Turkish
			]);
			_detector = builder.Build();
		}

		internal string Detect(string sentence, string document)
		{
			string? language = Identify(sentence);
			if (language != null)
			{
				return language;
			}

			if (_document != document)
			{
				_documentLanguage = Identify(document);
				_document = document;
			}

			return _documentLanguage ?? "en";
		}

		private string? Identify(string text)
		{
			if (string.IsNullOrWhiteSpace(text))
			{
				return null;
			}

			double best = 0;
			double next = 0;
			LinguaLanguage language = LinguaLanguage.English;
			foreach (LinguaPrediction prediction in _detector.PredictLanguages(text, 2))
			{
				if (prediction.Confidence > best)
				{
					next = best;
					best = prediction.Confidence;
					language = prediction.Language;
				}
				else if (prediction.Confidence > next)
				{
					next = prediction.Confidence;
				}
			}

			if (best - next < 0.08)
			{
				return null;
			}

			if (language is LinguaLanguage.Bokmal or LinguaLanguage.Nynorsk)
			{
				return "no";
			}

			return _detector.GetLanguageCode(language, LinguaLanguageCode.Alpha2).ToLowerInvariant();
		}

		public void Dispose()
		{
			_detector.Dispose();
		}
	}
}
