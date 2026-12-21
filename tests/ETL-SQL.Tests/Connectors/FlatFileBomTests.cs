using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Connectors.FlatFile;
using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Connectors
{
    /// <summary>
    /// GitHub #165: <c>BOM = ON | OFF</c> controls the byte order mark a FLATFILE write puts at the
    /// start of a UTF-8, UTF-16 or UTF-32 file. The default stays ON, so existing output is unchanged.
    /// </summary>
    [Trait("Connector", "FLATFILE")]
    [Trait("CertificationClass", "LocalRealIntegration")]
    public sealed class FlatFileBomTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-bom-" + Guid.NewGuid().ToString("N"));

        public FlatFileBomTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }

        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };
        private static readonly byte[] Utf16Bom = { 0xFF, 0xFE };
        private static readonly byte[] Utf32Bom = { 0xFF, 0xFE, 0x00, 0x00 };

        private static async Task WriteAsync(string path, Dictionary<string, string>? options, bool append = false, string id = "1")
        {
            var ds = new FlatFileDataSource(SystemExecutionContext.Instance, path, options);
            var table = new ETL_SQL.Data.DataTable();
            table.SetColumns(new[] { "id", "name" });
            var row = table.NewRow(); row["id"] = id; row["name"] = "Ä"; await table.AddRowAsync(row);
            await ds.WriteBatches(new[] { table }.ToAsyncEnumerable(), append);
        }

        private static async Task<List<string>> ReadHeaderAndNamesAsync(string path, Dictionary<string, string>? options)
        {
            var ds = new FlatFileDataSource(SystemExecutionContext.Instance, path, options);
            var batches = await ds.ReadBatches().ToListAsync();
            var rows = batches.SelectMany(b => b.Rows).ToList();
            return batches[0].ColumnNames.Concat(rows.Select(r => $"{r["id"]}:{r["name"]}")).ToList();
        }

        private static int CountOccurrences(byte[] haystack, byte[] needle)
        {
            int count = 0;
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
                if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) count++;
            return count;
        }

        [Theory]
        [InlineData(null)]
        [InlineData("ON")]
        [InlineData("TRUE")]
        public async Task Utf8WriteStartsWithTheBomByDefaultAndWhenOn(string? bom)
        {
            var path = Path.Combine(_dir, "on.csv");
            var options = bom == null ? null : new Dictionary<string, string> { ["BOM"] = bom };

            await WriteAsync(path, options);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(Utf8Bom, bytes.Take(3));
            Assert.Equal(new[] { "id", "name", "1:Ä" }, await ReadHeaderAndNamesAsync(path, options));
        }

        [Theory]
        [InlineData("UTF8", "OFF")]
        [InlineData("UTF8", "FALSE")]
        [InlineData("UTF16", "OFF")]
        [InlineData("UNICODE", "off")]
        [InlineData("UTF32", "OFF")]
        public async Task BomOffWritesNoByteOrderMarkAndReadsBack(string encoding, string bom)
        {
            var path = Path.Combine(_dir, "off.csv");
            var options = new Dictionary<string, string> { ["ENCODING"] = encoding, ["BOM"] = bom };

            await WriteAsync(path, options);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal((byte)'i', bytes[0]);
            Assert.Equal(new[] { "id", "name", "1:Ä" }, await ReadHeaderAndNamesAsync(path, options));
        }

        [Theory]
        [InlineData("UTF16")]
        [InlineData("UTF32")]
        public async Task WideEncodingsKeepTheirBomByDefault(string encoding)
        {
            var path = Path.Combine(_dir, "wide.csv");
            var options = new Dictionary<string, string> { ["ENCODING"] = encoding };

            await WriteAsync(path, options);

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(encoding == "UTF16" ? Utf16Bom : Utf32Bom, bytes.Take(encoding == "UTF16" ? 2 : 4));
        }

        [Fact]
        public async Task AFileWithoutABomStartsWithTheFirstHeaderCharacterSoStrictParsersSeeTheName()
        {
            var path = Path.Combine(_dir, "strict.csv");
            await WriteAsync(path, new Dictionary<string, string> { ["BOM"] = "OFF" });

            var withBom = Path.Combine(_dir, "strict-default.csv");
            await WriteAsync(withBom, null);
            Assert.Equal("﻿id,name", new System.Text.UTF8Encoding(false).GetString(await File.ReadAllBytesAsync(withBom)).Split('\n')[0].TrimEnd('\r'));

            // GetString keeps a BOM as U+FEFF, the way Python's 'utf-8' codec does; a StreamReader would strip it.
            var text = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(await File.ReadAllBytesAsync(path));
            var firstLine = text.Split('\n')[0].TrimEnd('\r');

            Assert.Equal("id,name", firstLine);
        }

        [Theory]
        [InlineData("OFF")]
        [InlineData("ON")]
        public async Task AppendingNeverAddsASecondBom(string bom)
        {
            var path = Path.Combine(_dir, "append.csv");
            var options = new Dictionary<string, string> { ["BOM"] = bom };

            await WriteAsync(path, options);
            await WriteAsync(path, options, append: true, id: "2");

            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(bom == "ON" ? 1 : 0, CountOccurrences(bytes, Utf8Bom));
            Assert.Equal(new[] { "id", "name", "1:Ä", "2:Ä" }, await ReadHeaderAndNamesAsync(path, options));
        }

        [Fact]
        public async Task ReadingAFileThatHasABomWithBomOffStillStripsIt()
        {
            var path = Path.Combine(_dir, "read.csv");
            await WriteAsync(path, null);

            var read = await ReadHeaderAndNamesAsync(path, new Dictionary<string, string> { ["BOM"] = "OFF" });

            Assert.Equal("id", read[0]);
        }

        [Fact]
        public async Task CompressedAndTransactionalWritesHonourBomOff()
        {
            var zipped = Path.Combine(_dir, "packed.csv.zip");
            var zipOptions = new Dictionary<string, string> { ["BOM"] = "OFF", ["COMPRESS"] = "ON" };
            await WriteAsync(zipped, zipOptions);
            using (var archive = System.IO.Compression.ZipFile.OpenRead(zipped))
            await using (var entry = archive.Entries.Single().Open())
            {
                var first = new byte[3];
                await entry.ReadExactlyAsync(first);
                Assert.Equal((byte)'i', first[0]);
            }

            var staged = Path.Combine(_dir, "staged.csv");
            await WriteAsync(staged, new Dictionary<string, string> { ["BOM"] = "OFF", ["TRANSACTIONAL"] = "ON" });
            Assert.Equal((byte)'i', (await File.ReadAllBytesAsync(staged))[0]);
        }

        [Fact]
        public void BomIsAnAdvertisedOptionWithOnAndOffValues()
        {
            var connector = new FlatFileConnector();

            Assert.Equal(new[] { "ON", "OFF" }, connector.GetSupportedOptions()["BOM"]);
            Assert.Equal(new[] { "ON", "OFF" }, connector.GetOptionValues()["BOM"]);
            Assert.Contains("BOM", connector.GetHelp());
        }
    }
}
