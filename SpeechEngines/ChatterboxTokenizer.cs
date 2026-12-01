using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TextNarrator
{
	internal sealed class ChatterboxTokenizer
	{
		private const uint MAP_SIMPLIFIED_CHINESE = 0x02000000;
		private static readonly Regex _allCapsWords = new Regex(@"(?<![\p{L}\p{M}\p{Nd}_])(?<![\p{L}\p{M}]['’])\p{Lu}\p{M}*(?:['’]?\p{Lu}\p{M}*)+(?!['’]?[\p{L}\p{M}\p{Nd}_])", RegexOptions.CultureInvariant);
		private static readonly Regex _pieces = new Regex(@"\[cj_[a-z0-9.]\]|\w+|[^\w\s\[]+|\[", RegexOptions.CultureInvariant);
		private static readonly Regex _cyrillicWords = new Regex(@"[\p{IsCyrillic}\u0301\u0308]+", RegexOptions.CultureInvariant);
		private static readonly Regex _greekInitial = new Regex(@"^\P{L}*([\u0391-\u03AB])(?=\p{M}*(?:[\u03B1-\u03C9]\p{M}*)+(?!\p{L}))", RegexOptions.CultureInvariant);
		private readonly Dictionary<string, long> _vocabulary = new Dictionary<string, long>(StringComparer.Ordinal);
		private readonly Dictionary<string, int> _ranks = new Dictionary<string, int>(StringComparer.Ordinal);
		private readonly string _modelDirectory;
		private Dictionary<string, string>? _cangjie;
		private HashSet<string>? _chineseWords;
		private Dictionary<string, string>? _japaneseReadings;
		private Dictionary<string, string>? _russianStress;

		internal ChatterboxTokenizer(string modelDirectory)
		{
			_modelDirectory = modelDirectory;
			using FileStream stream = File.OpenRead(Path.Combine(modelDirectory, "tokenizer.json"));
			using JsonDocument document = JsonDocument.Parse(stream);
			JsonElement model = document.RootElement.GetProperty("model");
			foreach (JsonProperty token in model.GetProperty("vocab").EnumerateObject())
			{
				_vocabulary.Add(token.Name, token.Value.GetInt64());
			}

			foreach (JsonElement added in document.RootElement.GetProperty("added_tokens").EnumerateArray())
			{
				_vocabulary.TryAdd(added.GetProperty("content").GetString()!, added.GetProperty("id").GetInt64());
			}

			int rank = 0;
			foreach (JsonElement merge in model.GetProperty("merges").EnumerateArray())
			{
				string pair = merge.ValueKind == JsonValueKind.String ? merge.GetString()! : merge[0].GetString() + " " + merge[1].GetString();
				_ranks.Add(pair, rank++);
			}
		}

		internal long[] Encode(string text, string language)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(text);
			if (!_vocabulary.TryGetValue($"[{language}]", out long languageId))
			{
				throw new ArgumentException("The ONNX model does not contain the selected language.", nameof(language));
			}

			TextInfo casing = CultureInfo.GetCultureInfo(language).TextInfo;
			string recased = _allCapsWords.Replace(text, match => match.Value[..1] + casing.ToLower(match.Value[1..]));
			// Only this tokenizer can introduce control tokens into narration.
			string normalized = recased.Normalize(NormalizationForm.FormKD).Replace('[', '(').Replace(']', ')').Replace('<', '(').Replace('>', ')');
			switch (language)
			{
				case "el":
				{
					// The model can mispronounce the first normally capitalized Greek word.
					Match initial = _greekInitial.Match(normalized);
					if (initial.Success)
					{
						int index = initial.Groups[1].Index;
						normalized = normalized[..index] + char.ToLowerInvariant(normalized[index]) + normalized[(index + 1)..];
					}

					break;
				}
				case "zh":
				{
					normalized = ConvertChinese(normalized.Replace('。', '.'));
					break;
				}
				case "ja":
				{
					normalized = ConvertJapanese(normalized);
					break;
				}
				case "ru":
				{
					normalized = ApplyRussianStress(normalized.Normalize(NormalizationForm.FormC)).Normalize(NormalizationForm.FormKD);
					break;
				}
				default:
				{
					break;
				}
			}

			List<long> ids = new List<long> { 6563, 255, languageId };
			string[] words = normalized.Split(' ');
			for (int wordIndex = 0; wordIndex < words.Length; wordIndex++)
			{
				if (wordIndex > 0)
				{
					ids.Add(2);
				}

				foreach (Match match in _pieces.Matches(words[wordIndex]))
				{
					if (language == "zh" && match.Value.StartsWith("[cj_", StringComparison.Ordinal))
					{
						ids.Add(_vocabulary.GetValueOrDefault(match.Value, 1));
						continue;
					}

					List<string> parts = new List<string>();
					foreach (Rune rune in match.Value.EnumerateRunes())
					{
						parts.Add(rune.ToString());
					}

					while (parts.Count > 1)
					{
						int bestRank = int.MaxValue;
						int bestIndex = -1;
						for (int index = 0; index < parts.Count - 1; index++)
						{
							if (_ranks.TryGetValue(parts[index] + " " + parts[index + 1], out int rank) && rank < bestRank)
							{
								bestRank = rank;
								bestIndex = index;
							}
						}

						if (bestIndex < 0)
						{
							break;
						}

						parts[bestIndex] += parts[bestIndex + 1];
						parts.RemoveAt(bestIndex + 1);
					}

					foreach (string piece in parts)
					{
						long id = _vocabulary.GetValueOrDefault(piece, 1);
						ids.Add(id is > 0 and < 6561 ? id : 1);
					}
				}
			}

			ids.AddRange(new long[] { 0, 6561, 6561 });
			return ids.ToArray();
		}

		[DllImport("kernel32.dll", EntryPoint = "LCMapStringEx", CharSet = CharSet.Unicode, ExactSpelling = true)]
		private static extern int MapChinese(string locale, uint flags, string source, int sourceLength, [Out] char[]? destination, int capacity, nint version, nint reserved, nint sortHandle);

		private string ConvertChinese(string text)
		{
			// The segmentation dictionary and Mandarin model handle simplified Chinese more consistently.
			int mappedLength = MapChinese("zh-CN", MAP_SIMPLIFIED_CHINESE, text, text.Length, null, 0, 0, 0, 0);
			if (mappedLength > 0)
			{
				char[] mapped = new char[mappedLength];
				int written = MapChinese("zh-CN", MAP_SIMPLIFIED_CHINESE, text, text.Length, mapped, mapped.Length, 0, 0, 0);
				if (written > 0)
				{
					text = new string(mapped, 0, written);
				}
			}

			_cangjie ??= JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(_modelDirectory, "Cangjie5_TC.json"))) ?? throw new InvalidDataException("The Chinese character table is empty.");
			_chineseWords ??= new HashSet<string>(File.ReadLines(Path.Combine(_modelDirectory, "chinese_words.txt")), StringComparer.Ordinal);
			StringBuilder result = new StringBuilder(text.Length);
			bool previousWord = false;
			for (int index = 0; index < text.Length;)
			{
				Rune first = Rune.GetRuneAt(text, index);
				if (!_cangjie.ContainsKey(first.ToString()))
				{
					result.Append(first.ToString());
					index += first.Utf16SequenceLength;
					previousWord = false;
					continue;
				}

				int length = first.Utf16SequenceLength;
				for (int candidate = Math.Min(24, text.Length - index); candidate > length; candidate--)
				{
					if (_chineseWords.Contains(text.Substring(index, candidate)))
					{
						length = candidate;
						break;
					}
				}

				if (previousWord)
				{
					result.Append(' ');
				}

				foreach (Rune rune in text.AsSpan(index, length).EnumerateRunes())
				{
					string glyph = rune.ToString();
					if (_cangjie.TryGetValue(glyph, out string? code))
					{
						foreach (char symbol in code)
						{
							result.Append("[cj_").Append(symbol).Append(']');
						}

						result.Append("[cj_.]");
					}
					else
					{
						result.Append(glyph);
					}
				}

				index += length;
				previousWord = true;
			}

			return result.ToString();
		}

		private string ConvertJapanese(string text)
		{
			_japaneseReadings ??= ReadDictionary("japanese_readings.tsv");
			StringBuilder readings = new StringBuilder(text.Length);
			for (int index = 0; index < text.Length;)
			{
				string? reading = null;
				int length = Math.Min(24, text.Length - index);
				while (length > 0)
				{
					if (_japaneseReadings.TryGetValue(text.Substring(index, length), out reading))
					{
						break;
					}

					length--;
				}

				if (reading != null)
				{
					readings.Append(reading);
					index += length;
				}
				else
				{
					Rune rune = Rune.GetRuneAt(text, index);
					readings.Append(rune.ToString());
					index += rune.Utf16SequenceLength;
				}
			}

			for (int index = 0; index < readings.Length; index++)
			{
				char character = readings[index];
				if (character is >= '\u30A1' and <= '\u30F6')
				{
					readings[index] = (char)(character - 0x60);
				}
			}

			return readings.ToString();
		}

		private string ApplyRussianStress(string text)
		{
			_russianStress ??= ReadDictionary("russian_stress.tsv");
			return _cyrillicWords.Replace(text, match =>
			{
				string word = match.Value;
				if (word.Contains('\u0301') || word.Contains('\u0308'))
				{
					return word;
				}

				string key = word.ToLowerInvariant().Replace('ё', 'е').Normalize(NormalizationForm.FormKD);
				if (!_russianStress.TryGetValue(key, out string? value) || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int position) || position >= word.Length)
				{
					return word;
				}

				return word.Insert(position + 1, "\u0301");
			});
		}

		private Dictionary<string, string> ReadDictionary(string fileName)
		{
			Dictionary<string, string> entries = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (string row in File.ReadLines(Path.Combine(_modelDirectory, fileName)))
			{
				int delimiter = row.IndexOf('\t');
				if (delimiter > 0)
				{
					entries.TryAdd(row[..delimiter].Normalize(NormalizationForm.FormKD), row[(delimiter + 1)..]);
				}
			}

			return entries;
		}
	}
}
