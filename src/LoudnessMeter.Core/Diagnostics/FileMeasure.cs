using System;
using System.Globalization;
using System.IO;
using System.Text;
using LoudnessMeter.Dsp;

namespace LoudnessMeter;

/// <summary>Offline measurement of a WAV file, used to cross-check against other meters.</summary>
public static class FileMeasure
{
    public static void Run(string path)
    {
        var sb = new StringBuilder();
        try
        {
            (float[] samples, int rate, int channels) = ReadWav(path);
            int frames = samples.Length / channels;

            var analyzer = new LoudnessAnalyzer(rate, channels);
            analyzer.Process(samples, frames);
            LoudnessAnalyzer.Snapshot s = analyzer.GetSnapshot();

            sb.AppendLine(Path.GetFileName(path));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "format: {0} Hz / {1} ch / {2:0.000} s", rate, channels, (double)frames / rate));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "integrated {0,8:0.00} LUFS", s.Integrated));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "short-term {0,8:0.00} LUFS", s.ShortTerm));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "true peak  {0,8:0.00} dBTP", s.TruePeakDb));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "sample peak{0,8:0.00} dBFS", s.SamplePeakDb));
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR: " + ex.Message);
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-file.txt"), sb.ToString());
    }

    private static (float[] Samples, int Rate, int Channels) ReadWav(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);

        if (bytes.Length < 12 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
            throw new InvalidDataException("不是 RIFF/WAVE 文件。");

        int channels = 0, rate = 0, bits = 0, format = 0;
        int dataOffset = -1, dataLength = 0;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            string id = Encoding.ASCII.GetString(bytes, pos, 4);
            int size = BitConverter.ToInt32(bytes, pos + 4);
            int body = pos + 8;

            if (id == "fmt ")
            {
                format = BitConverter.ToInt16(bytes, body);
                channels = BitConverter.ToInt16(bytes, body + 2);
                rate = BitConverter.ToInt32(bytes, body + 4);
                bits = BitConverter.ToInt16(bytes, body + 14);

                if (format == 0xFFFE && size >= 40)
                {
                    Guid sub = new(BitConverter.ToInt32(bytes, body + 24), BitConverter.ToInt16(bytes, body + 28),
                        BitConverter.ToInt16(bytes, body + 30), bytes[body + 32], bytes[body + 33], bytes[body + 34],
                        bytes[body + 35], bytes[body + 36], bytes[body + 37], bytes[body + 38], bytes[body + 39]);
                    format = sub == new Guid("00000003-0000-0010-8000-00AA00389B71") ? 3 : 1;
                }
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataLength = Math.Min(size, bytes.Length - body);
            }

            pos = body + size + (size & 1);
        }

        if (dataOffset < 0 || channels <= 0 || rate <= 0) throw new InvalidDataException("WAV 结构不完整。");

        int bytesPerSample = bits / 8;
        int count = dataLength / bytesPerSample;
        var samples = new float[count];

        if (format == 3 && bits == 32)
        {
            for (int i = 0; i < count; i++)
                samples[i] = BitConverter.ToSingle(bytes, dataOffset + i * 4);
        }
        else if (format == 1 && bits == 16)
        {
            for (int i = 0; i < count; i++)
                samples[i] = BitConverter.ToInt16(bytes, dataOffset + i * 2) / 32768f;
        }
        else
        {
            throw new NotSupportedException($"暂不支持 {bits} 位 / 格式 {format} 的 WAV。");
        }

        return (samples, rate, channels);
    }
}
