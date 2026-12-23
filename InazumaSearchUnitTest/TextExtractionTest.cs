using System;
using System.IO;
using System.Linq;
using System.Text;
using InazumaSearch.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class TextExtractionTest
    {
        private const int Boundary = 10 * 1024 * 1024;
        private const string Sample = "日本語 ABC123\r\n🔍Z";

        private static void Check(byte[] bytes, string expected, int maxSizeMB = 200)
        {
            Application.ExtractFileResult result;
            using (var stream = new MemoryStream(bytes))
                result = Application.ExtractText(stream, maxSizeMB);
            if (expected == null)
                Assert.IsInstanceOfType(result, typeof(Application.ExtractFileFailed));
            else
                Assert.IsTrue(expected == (result as Application.ExtractFileSuccess)?.Body, "長さ " + bytes.Length);
        }

        [TestMethod]
        public void BomTakesPrecedenceAndIsRemovedOnce()
        {
            foreach (var enc in new[] { Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8,
                                        Encoding.UTF32, new UTF32Encoding(true, true) })
            {
                Check(enc.GetPreamble(), "");
                Check(enc.GetPreamble().Concat(enc.GetBytes(Sample)).ToArray(), Sample);
                Check(enc.GetPreamble().Concat(enc.GetBytes("\uFEFF" + Sample + "\0")).ToArray(), "\uFEFF" + Sample);
            }
            Check(new byte[0], "");
            Check(Encoding.UTF8.GetBytes(Sample), Sample);
            Check(Encoding.GetEncoding(932).GetBytes("日本語ABC\0\0"), "日本語ABC");
        }

        [TestMethod]
        public void ValidLengthsAroundTenMiB()
        {
            foreach (var enc in new[] { Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8, Encoding.UTF32,
                                        new UTF32Encoding(true, true), new UTF8Encoding(false), Encoding.GetEncoding(932) })
            {
                int unit = enc.GetByteCount("a");
                string suffix = enc.CodePage == 932 ? "日本語ABC" : Sample;
                int overhead = enc.GetPreamble().Length + enc.GetByteCount(suffix);
                for (int delta = -1; delta <= 1; delta++)
                {
                    string expected = new string('a', (Boundary - overhead) / unit + delta) + suffix;
                    var bytes = new byte[Boundary + unit * delta];
                    enc.GetPreamble().CopyTo(bytes, 0);
                    enc.GetBytes(expected, 0, expected.Length, bytes, enc.GetPreamble().Length);
                    Check(bytes, expected);
                }
            }
            Check(new byte[Boundary + 1], null, 10);
        }

        [TestMethod]
        public void InvalidBomBodyNeverFallsBackToGuessing()
        {
            foreach (var enc in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
            {
                foreach (int size in new[] { 2, Boundary + 2 })
                {
                    var bytes = new byte[size + 2];
                    enc.GetPreamble().CopyTo(bytes, 0);
                    enc.GetBytes("X").CopyTo(bytes, 2);
                    int high = size + (enc == Encoding.Unicode ? 1 : 0);
                    bytes[high] = 0xd8;
                    Check(bytes, null);
                    bytes[high] = 0xdc;
                    Check(bytes, null);
                    Check(bytes.Take(size + 1).ToArray(), null);
                }
            }
            Check(new byte[] { 0xff, 0xfe, 0, 0, 65, 0 }, null);
            Check(new byte[] { 0xef, 0xbb, 0xbf, 0xc2 }, null);
        }

        [TestMethod]
        public void JapaneseAfterLongAsciiPrefix()
        {
            foreach (var enc in new[] { new UTF8Encoding(false), Encoding.GetEncoding(932) })
            {
                for (int delta = -2; delta <= 1; delta++)
                {
                    var expected = new string('a', Boundary + delta) + "日本語の記録と末尾の文字列";
                    Check(enc.GetBytes(expected), expected);
                }
            }
        }
    }
}
