using System;
using System.IO;
using System.Buffers.Binary;
using System.Text;

namespace TextNarrator
{
	internal static class ChatterboxWaveAudio
	{
		internal static float[] Decode(byte[] bytes)
		{
			if (bytes.Length < 44 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" || Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE" || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != bytes.Length - 8)
			{
				throw new InvalidDataException("Invalid RIFF WAV reference.");
			}

			ushort format = 0;
			ushort bits = 0;
			int dataOffset = 0;
			int dataLength = 0;
			for (long offset = 12; offset + 8 <= bytes.Length;)
			{
				int chunk = (int)offset;
				uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(chunk + 4));
				if (offset + 8 + length > bytes.Length)
				{
					throw new InvalidDataException("Truncated WAV chunk.");
				}

				string tag = Encoding.ASCII.GetString(bytes, chunk, 4);
				if (tag == "fmt ")
				{
					if (length < 16)
					{
						throw new InvalidDataException("Truncated WAV format.");
					}

					format = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunk + 8));
					ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunk + 10));
					uint rate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(chunk + 12));
					ushort alignment = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunk + 20));
					bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunk + 22));
					if (channels != 1 || rate != 24000 || alignment != bits / 8 || !((format == 1 && bits == 16) || (format == 3 && bits == 32)))
					{
						throw new InvalidDataException("Reference must be mono 24000 Hz PCM16 or IEEE float32 WAV.");
					}
				}
				else if (tag == "data")
				{
					dataOffset = chunk + 8;
					dataLength = checked((int)length);
				}

				offset += 8L + length + (length & 1);
			}

			if (format == 0 || dataOffset == 0 || dataLength == 0 || dataLength % (bits / 8) != 0 || dataLength / (bits / 8) > 24000 * 30)
			{
				throw new InvalidDataException("Reference needs audio of at most 30 seconds with complete samples.");
			}

			float[] samples = new float[dataLength / (bits / 8)];
			float peak = 0;
			for (int index = 0; index < samples.Length; index++)
			{
				ReadOnlySpan<byte> sample = bytes.AsSpan(dataOffset + index * (bits / 8));
				float value = format == 1 ? BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f : BinaryPrimitives.ReadSingleLittleEndian(sample);
				if (!float.IsFinite(value))
				{
					throw new InvalidDataException("Reference contains invalid audio samples.");
				}

				samples[index] = value;
				peak = Math.Max(peak, Math.Abs(value));
			}

			if (peak < 0.001f)
			{
				throw new InvalidDataException("Reference audio is silent.");
			}

			return samples;
		}

		internal static byte[] Encode(ReadOnlySpan<float> samples)
		{
			float peak = 0;
			foreach (float sample in samples)
			{
				if (!float.IsFinite(sample))
				{
					throw new InvalidDataException("Generated audio contains non-finite samples.");
				}

				peak = Math.Max(peak, Math.Abs(sample));
			}

			if (peak < 0.001f)
			{
				throw new InvalidDataException("Generated audio is silent or empty.");
			}

			float gain = peak > 0.98f ? 0.98f / peak : 1f;
			using MemoryStream stream = new MemoryStream(44 + samples.Length * 2);
			using BinaryWriter writer = new BinaryWriter(stream, Encoding.ASCII, true);
			writer.Write("RIFF"u8);
			writer.Write(36 + samples.Length * 2);
			writer.Write("WAVEfmt "u8);
			writer.Write(16);
			writer.Write((ushort)1);
			writer.Write((ushort)1);
			writer.Write(24000);
			writer.Write(48000);
			writer.Write((ushort)2);
			writer.Write((ushort)16);
			writer.Write("data"u8);
			writer.Write(samples.Length * 2);
			foreach (float sample in samples)
			{
				writer.Write((short)Math.Clamp(MathF.Floor(sample * gain * 32768f), short.MinValue, short.MaxValue));
			}

			return stream.ToArray();
		}
	}
}
