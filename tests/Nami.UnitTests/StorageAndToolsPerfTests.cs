using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Nami.Collector.Ingestion;
using Nami.Collector.Storage;
using Nami.Tools;

namespace Nami.UnitTests;

[TestClass]
[TestCategory("Unit")]
public sealed class StorageAndToolsPerfTests
{
    [TestMethod]
    [DataRow(new string[0], 75, ArgumentsDisplayName = "Default projection emits all four required fields")]
    [DataRow(new[] { "body" }, 12, ArgumentsDisplayName = "Body only")]
    [DataRow(new[] { "service" }, 15, ArgumentsDisplayName = "Service only")]
    [DataRow(new[] { "severity" }, 17, ArgumentsDisplayName = "Severity only")]
    [DataRow(new[] { "timestamp" }, 37, ArgumentsDisplayName = "Timestamp only")]
    [DataRow(new[] { "body", "body", "timestamp" }, 47, ArgumentsDisplayName = "Duplicate fields are counted once")]
    [DataRow(new[] { "trace_id", "span_id", "attributes" }, 3, ArgumentsDisplayName = "Optional-only fields fall back to empty object")]
    public void LogsSearch_MinBytesPerRow_MatchesGuaranteedSerializedBounds(string[] fields, int expectedMinBytes)
    {
        var minBytes = LogsSearchTool.MinBytesPerRow(fields);
        Assert.AreEqual(expectedMinBytes, minBytes);

        // Construct the shortest possible LogHit that BuildLogHit can emit: epoch timestamp, 1-byte severity,
        // empty body, empty service, and all nullable fields absent.
        var shortestHit = LogsSearchTool.BuildLogHit(0UL, "x", 0, "", null, null, "", null, null);
        var projected = ToolAnswerRedactor.Project(shortestHit, fields);
        var actualSerializedWithComma = Encoding.UTF8.GetByteCount(projected.ToJsonString()) + 1;
        Assert.IsLessThanOrEqualTo(actualSerializedWithComma, minBytes,
            $"MinBytesPerRow ({minBytes}) must never exceed shortest serialized row ({actualSerializedWithComma}): {projected.ToJsonString()}");
    }

    [TestMethod]
    public void LogsSearch_PageCapacity_CapsDefaultProjectionAbout25xLowerThanBefore()
    {
        const int DefaultBudget = 32768;
        var capacity = LogsSearchTool.PageCapacity([], DefaultBudget);
        var legacyCapacity = DefaultBudget / 3 + 2;

        Assert.AreEqual(438, capacity);
        Assert.IsGreaterThan(24.0, (double)legacyCapacity / capacity);
        Assert.IsTrue(LogsSearchTool.WantsService([]));
        Assert.IsTrue(LogsSearchTool.WantsService(["body", "service"]));
        Assert.IsFalse(LogsSearchTool.WantsService(["body", "timestamp"]));
    }

    [TestMethod]
    [DataRow("ascii", "log", "log_", "checkout", "order accepted", ArgumentsDisplayName = "ASCII short segments")]
    [DataRow("utf8", "metric_instrument", "mi_", "café-日本語-🚀", "body-äöü-🔥", ArgumentsDisplayName = "Non-ASCII multi-byte UTF-8 and emoji")]
    [DataRow("long-1k", "log", "log_", "long-service", "long-body", ArgumentsDisplayName = "Long >512B/1024B payload spills to ArrayPool")]
    [DataRow("long-64k", "metric_series", "ms_", "huge-service", "huge-body", ArgumentsDisplayName = "64 KiB service name spills and grows buffer")]
    public void StorageIdentity_ZeroAllocPaths_MatchReferenceSha256Recipe(string shape, string domain, string prefix,
        string serviceSeed, string bodySeed)
    {
        var service = shape switch
        {
            "long-1k" => new string('s', 1200) + "-é-🚀",
            "long-64k" => new string('x', 65_536),
            _ => serviceSeed
        };
        var body = shape == "long-1k" ? new string('b', 900) : bodySeed;

        var reference = ReferenceIdentity(domain, prefix, builder =>
        {
            builder.AppendSegment(service, true);
            builder.AppendSegment(null, true);
            builder.AppendSegment("", true);
            builder.AppendSegment(body, true);
        });

        var fromStringBuilder = StorageIdentity.Compute(domain, prefix, builder =>
        {
            builder.AppendSegment(service, true);
            builder.AppendSegment(null, true);
            builder.AppendSegment("", true);
            builder.AppendSegment(body, true);
        });

        var fromSegmentWriter = StorageIdentity.Compute(domain, prefix, (service, body),
            static (ref writer, state) =>
            {
                writer.AppendSegment(state.service);
                writer.AppendSegment((string?)null);
                writer.AppendSegment("");
                writer.AppendSegment(state.body);
            });

        Assert.AreEqual(reference, fromStringBuilder, shape);
        Assert.AreEqual(reference, fromSegmentWriter, shape);
    }

    [TestMethod]
    public void StorageIdentity_NumericSegmentsAndSplitSurrogateAcrossChunks_MatchReference()
    {
        // Force multiple StringBuilder chunks with an emoji surrogate pair crossing chunk boundaries,
        // and cover every numeric AppendSegment overload.
        var emoji = "\U0001F680";
        var prefixChars = new string('a', 511);
        var suffixChars = new string('z', 513);

        var reference = ReferenceIdentity("log", "log_", builder =>
        {
            builder.AppendSegment(prefixChars + emoji + suffixChars, true);
            builder.AppendSegment(((byte)9).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment((-42).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(uint.MaxValue.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(ulong.MaxValue.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(123456789UL.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(null, true);
        });

        // Build chunked StringBuilder where high surrogate lands at the end of a chunk and low surrogate starts the next.
        var fromChunkedBuilder = StorageIdentity.Compute("log", "log_", builder =>
        {
            builder.Append((prefixChars.Length + emoji.Length + suffixChars.Length).ToString(CultureInfo.InvariantCulture))
                .Append(':');
            builder.Append(prefixChars);
            builder.Append(emoji[0]);
            builder.Append(emoji[1]);
            builder.Append(suffixChars);
            builder.Append('\n');
            builder.AppendSegment(((byte)9).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment((-42).ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(uint.MaxValue.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(ulong.MaxValue.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(123456789UL.ToString(CultureInfo.InvariantCulture), true);
            builder.AppendSegment(null, true);
        });

        var fromSegmentWriter = StorageIdentity.Compute("log", "log_", prefixChars + emoji + suffixChars,
            static (ref writer, payload) =>
            {
                writer.AppendSegment(payload);
                writer.AppendSegment((byte)9);
                writer.AppendSegment(-42);
                writer.AppendSegment(uint.MaxValue);
                writer.AppendSegment(ulong.MaxValue);
                writer.AppendSegment((ulong?)123456789UL);
                writer.AppendSegment((ulong?)null);
            });

        Assert.AreEqual(reference, fromChunkedBuilder);
        Assert.AreEqual(reference, fromSegmentWriter);
    }

    [TestMethod]
    [DataRow("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ArgumentsDisplayName = "Empty key matches SHA-256 golden vector")]
    [DataRow("nami_read_secret_key", null, ArgumentsDisplayName = "Short ASCII key uses stackalloc path")]
    [DataRow("256-bytes", null, ArgumentsDisplayName = "Exact 256-byte stackalloc boundary")]
    [DataRow("257-bytes", null, ArgumentsDisplayName = "257-byte key spills to ArrayPool")]
    [DataRow("key-🔑-日本語-café", null, ArgumentsDisplayName = "Non-ASCII UTF-8 key")]
    public void HostedProjects_Hash_MatchesReferenceSha256AcrossLengthsAndEncodings(string keySpec, string? pinnedGolden)
    {
        var key = keySpec switch
        {
            "256-bytes" => new string('k', 256),
            "257-bytes" => new string('k', 257),
            _ => keySpec
        };

        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var actual = HostedProjects.Hash(key);

        Assert.AreEqual(expected, actual);
        if (pinnedGolden is not null)
            Assert.AreEqual(pinnedGolden, actual);
    }

    [TestMethod]
    public void Cursor_EncodeAndDecode_MatchesRfc4648Base64UrlWireFormat()
    {
        // Cover payload lengths mod 3 == 0, 1, 2, characters producing Base64Url '-' / '_', and >256-byte cursor.
        (string Snapshot, string Tool, int Offset, string QueryHash)[] cases =
        [
            ("snap-0", "logs_search", 0, new string('a', 64)),
            ("snap-01", "logs_search", 15, new string('b', 64)),
            ("snap-012", "traces_slowest", 438, new string('c', 64)),
            ("snap-?>??", "sessions_get", 9999, "???>>>~~~" + new string('d', 55)),
            (new string('s', 200), "logs_search", 12345, new string('e', 200))
        ];

        foreach (var (snapshot, tool, offset, queryHash) in cases)
        {
            var payload = string.Join('|', snapshot, tool, offset.ToString(CultureInfo.InvariantCulture), queryHash);
            var expectedWire = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var encoded = ToolPaginator.Cursor.Encode(snapshot, tool, offset, queryHash);
            Assert.AreEqual(expectedWire, encoded, payload);
            Assert.DoesNotContain('=', encoded);
            Assert.DoesNotContain('+', encoded);
            Assert.DoesNotContain('/', encoded);

            var decoded = ToolPaginator.Cursor.Decode(encoded);
            Assert.AreEqual(new ToolPaginator.Cursor(snapshot, tool, offset, queryHash), decoded);
        }
        // Valid padded Base64Url also decodes cleanly, matching prior PadRight semantics.
        Assert.AreEqual(
            new ToolPaginator.Cursor("snap", "tool", 0, "hash"),
            ToolPaginator.Cursor.Decode("c25hcHx0b29sfDB8aGFzaA=="));
    }

    [TestMethod]
    [DataRow("", ArgumentsDisplayName = "Empty cursor")]
    [DataRow("not base64", ArgumentsDisplayName = "Spaces and invalid characters")]
    [DataRow("YWJj=", ArgumentsDisplayName = "Malformed single-equals padding")]
    [DataRow("c25hcHx0b29sfDB8aGFzaA===", ArgumentsDisplayName = "Over-padded triple-equals rejected cleanly")]
    [DataRow("abc+def/ghi", ArgumentsDisplayName = "Standard Base64 plus and slash rejected")]
    [DataRow("abcde", ArgumentsDisplayName = "Invalid Base64Url length mod 4 == 1")]
    public void Cursor_Decode_InvalidAndPaddedInputs_ThrowToolInputException(string invalidCursor)
    {
        var error = Assert.ThrowsExactly<ToolInputException>(() => ToolPaginator.Cursor.Decode(invalidCursor));
        Assert.AreEqual("cursor", error.Field);
        Assert.Contains("next_cursor", error.Message);
    }

    private static string ReferenceIdentity(string domain, string prefix, Action<StringBuilder> appendSegments)
    {
        var builder = new StringBuilder(512);
        builder.Append(domain).Append('\n');
        appendSegments(builder);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return prefix + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
