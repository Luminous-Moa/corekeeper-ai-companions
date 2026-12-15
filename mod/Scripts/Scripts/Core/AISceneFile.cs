// The play file of scene lines (scene replay 설계 3판 2.10): UTF-8 lines in gzip, a new gzip member every N lines, so
// when the game is killed everything up to the last finished member stays readable. The game's background writer
// (AISceneLog) writes through Writer; the replay tool and core-tests read through ReadLines, which stops at a broken
// tail and says so.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

public static class AISceneFile
{
    public sealed class Writer : IDisposable
    {
        readonly Stream _out;
        readonly int _every;
        GZipStream _gz;
        int _inMember;
        public long Bytes { get; private set; }   // uncompressed bytes written
        public Writer(Stream output, int linesPerMember)
        {
            _out = output; _every = Math.Max(1, linesPerMember);
            _gz = new GZipStream(_out, CompressionMode.Compress, true);
        }
        public void Line(string line)
        {
            var b = Encoding.UTF8.GetBytes(line + "\n");
            _gz.Write(b, 0, b.Length);
            Bytes += b.Length;
            if (++_inMember >= _every) Cut();
        }
        /// <summary>Ends the open gzip member (it is readable from now on) and starts the next.</summary>
        public void Cut()
        {
            _gz.Dispose();
            _out.Flush();
            if (_out is FileStream fs) fs.Flush(true);
            _gz = new GZipStream(_out, CompressionMode.Compress, true);
            _inMember = 0;
        }
        public void Dispose()
        {
            if (_gz == null) return;
            _gz.Dispose(); _gz = null;
            _out.Flush();
            if (_out is FileStream fs) fs.Flush(true);
        }
    }

    /// <summary>Every whole line of a play file (all gzip members); tailBroken when the last member was cut off.</summary>
    public static List<string> ReadLines(Stream input, out bool tailBroken)
    {
        tailBroken = false;
        var lines = new List<string>();
        var raw = new MemoryStream();
        try
        {
            using (var gz = new GZipStream(input, CompressionMode.Decompress, true))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = gz.Read(buf, 0, buf.Length)) > 0) raw.Write(buf, 0, n);
            }
        }
        catch (InvalidDataException) { tailBroken = true; }
        catch (EndOfStreamException) { tailBroken = true; }
        string text = Encoding.UTF8.GetString(raw.ToArray());
        int start = 0;
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '\n') { lines.Add(text.Substring(start, i - start)); start = i + 1; }
        if (start < text.Length) tailBroken = true;   // a line without its end: the member was cut off inside it
        return lines;
    }
}
