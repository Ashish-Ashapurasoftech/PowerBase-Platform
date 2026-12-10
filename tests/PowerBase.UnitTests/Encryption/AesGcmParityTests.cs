using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Services;
using Xunit.Abstractions;

namespace PowerBase.UnitTests.Encryption;

/// <summary>
/// The pooled-cipher, span-based encryption (T-33a) must read and write exactly the bytes the old code did. The reference here is the
/// old algorithm copied verbatim (a new AesGcm per value, Convert.FromBase64String, byte[] for every piece): what it seals the new
/// services open, and the other way round, for every kind of value and for every way a string can fail to be a ciphertext.
/// </summary>
public class AesGcmParityTests(ITestOutputHelper output)
{
    private const long TenantId = 40022;
    private static readonly byte[] MasterKey = new byte[32].Select((_, i) => (byte)(i + 1)).ToArray();

    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Encryption:IsEncryptionLocal"] = "true",
        ["Encryption:MasterKey"] = Convert.ToBase64String(MasterKey),
    }).Build();

    private static (AesEncryptionService Aes, CachedDekEncryptionService Cached, LegacyService Legacy) Create()
    {
        var config = Config();
        var aes = new AesEncryptionService(config);
        return (aes, new CachedDekEncryptionService(config, aes), new LegacyService(aes));
    }

    /// <summary>The service as it was before: no cache, a new AesGcm and fresh arrays for every value, exceptions for every failure.
    /// It is deliberately NOT an <see cref="IEncryptionTryDecrypt"/>.</summary>
    private sealed class LegacyService(IEncryptionService keyGenerator) : IEncryptionService
    {
        public Task<string> GenerateAndWrapDekAsync(long tenantId, long appId, CancellationToken ct = default) => keyGenerator.GenerateAndWrapDekAsync(tenantId, appId, ct);
        public Task<string> RewrapDekAsync(string wrappedDek, long tenantId, long fromAppId, long toAppId, CancellationToken ct = default) => keyGenerator.RewrapDekAsync(wrappedDek, tenantId, fromAppId, toAppId, ct);

        public Task<string> EncryptDataAsync(string plaintext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(plaintext)) return Task.FromResult(plaintext);
            return Task.FromResult(Convert.ToBase64String(OldEncrypt(Encoding.UTF8.GetBytes(plaintext), OldDek(wrappedDek, tenantId, appId))));
        }

        public Task<string> DecryptDataAsync(string ciphertext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(ciphertext)) return Task.FromResult(ciphertext);
            return Task.FromResult(Encoding.UTF8.GetString(OldDecrypt(Convert.FromBase64String(ciphertext), OldDek(wrappedDek, tenantId, appId))));
        }

        public static byte[] OldDek(string wrappedDek, long tenantId, long appId)
        {
            var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, MasterKey, 32, BitConverter.GetBytes(tenantId), BitConverter.GetBytes(appId));
            return OldDecrypt(Convert.FromBase64String(wrappedDek), kek);
        }

        public static byte[] OldEncrypt(byte[] plaintext, byte[] key)
        {
            using var aes = new AesGcm(key, tagSizeInBytes: 16);
            var nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
            var result = new byte[nonce.Length + tag.Length + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, result, nonce.Length, tag.Length);
            Buffer.BlockCopy(ciphertext, 0, result, nonce.Length + tag.Length, ciphertext.Length);
            return result;
        }

        public static byte[] OldDecrypt(byte[] combined, byte[] key)
        {
            using var aes = new AesGcm(key, tagSizeInBytes: 16);
            var nonce = combined.AsSpan(0, 12);
            var tag = combined.AsSpan(12, 16);
            var ciphertext = combined.AsSpan(28);
            var plaintext = new byte[ciphertext.Length];
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }
    }

    /// <summary>Counts how a reader asked: through the throwing API or the Try one.</summary>
    private sealed class SpyService(IEncryptionService inner) : IEncryptionService, IEncryptionTryDecrypt
    {
        public int ThrowingCalls, TryCalls;
        public Task<string> GenerateAndWrapDekAsync(long tenantId, long appId, CancellationToken ct = default) => inner.GenerateAndWrapDekAsync(tenantId, appId, ct);
        public Task<string> RewrapDekAsync(string wrappedDek, long tenantId, long fromAppId, long toAppId, CancellationToken ct = default) => inner.RewrapDekAsync(wrappedDek, tenantId, fromAppId, toAppId, ct);
        public Task<string> EncryptDataAsync(string plaintext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default) => inner.EncryptDataAsync(plaintext, wrappedDek, tenantId, appId, ct);
        public Task<string> DecryptDataAsync(string ciphertext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ThrowingCalls);
            return inner.DecryptDataAsync(ciphertext, wrappedDek, tenantId, appId, ct);
        }
        public ValueTask<string?> TryDecryptDataAsync(string ciphertext, string wrappedDek, long tenantId, long appId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref TryCalls);
            return ((IEncryptionTryDecrypt)inner).TryDecryptDataAsync(ciphertext, wrappedDek, tenantId, appId, ct);
        }
    }

    public static IEnumerable<object[]> Values()
    {
        yield return new object[] { "a" };
        yield return new object[] { "1754996" };
        yield return new object[] { "Order ✓ ORD000123" };
        yield return new object[] { "Zażółć gęślą jaźń — 日本語のテキスト" };
        yield return new object[] { "emoji 😀👩‍👩‍👧 pair" };
        yield return new object[] { "lone surrogate \uD800 is replaced by U+FFFD in both" };
        yield return new object[] { "   leading and trailing spaces   " };
        yield return new object[] { "line1\r\nline2\ttab" };
        yield return new object[] { "{\"a\":[1,2,3],\"b\":\"x\"}" };
        // Around the 1 KB stack / pooled-buffer boundary of the codec, and well past it.
        foreach (var n in new[] { 2, 3, 100, 700, 745, 746, 800, 990, 1000, 1010, 1024, 1100, 5000, 100_000 })
            yield return new object[] { new string((char)('a' + n % 26), n) };
    }

    // ── old writes, new reads ─────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Values))]
    public async Task A_value_sealed_by_the_old_code_opens_with_the_new_services(string plaintext)
    {
        var (aes, cached, legacy) = Create();
        var dek = await legacy.GenerateAndWrapDekAsync(TenantId, 1);
        var sealedByOld = await legacy.EncryptDataAsync(plaintext, dek, TenantId, 1);
        var expected = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(plaintext));    // what the old round trip returns

        (await cached.DecryptDataAsync(sealedByOld, dek, TenantId, 1)).Should().Be(expected);
        (await cached.DecryptDataAsync(sealedByOld, dek, TenantId, 1)).Should().Be(expected, "the second read uses the cached cipher");
        (await aes.DecryptDataAsync(sealedByOld, dek, TenantId, 1)).Should().Be(expected);
        (await cached.TryDecryptDataAsync(sealedByOld, dek, TenantId, 1)).Should().Be(expected);
        (await aes.TryDecryptDataAsync(sealedByOld, dek, TenantId, 1)).Should().Be(expected);
    }

    // ── new writes, old reads ─────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Values))]
    public async Task A_value_sealed_by_the_new_services_opens_with_the_old_code(string plaintext)
    {
        var (aes, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var expected = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(plaintext));

        var fromCached = await cached.EncryptDataAsync(plaintext, dek, TenantId, 1);
        var fromAes = await aes.EncryptDataAsync(plaintext, dek, TenantId, 1);

        (await legacy.DecryptDataAsync(fromCached, dek, TenantId, 1)).Should().Be(expected);
        (await legacy.DecryptDataAsync(fromAes, dek, TenantId, 1)).Should().Be(expected);
        (await cached.DecryptDataAsync(fromAes, dek, TenantId, 1)).Should().Be(expected);
        (await aes.DecryptDataAsync(fromCached, dek, TenantId, 1)).Should().Be(expected);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("Order ✓ ORD000123")]
    [InlineData("😀 pair")]
    public async Task The_stored_layout_is_nonce_tag_ciphertext_and_each_seal_uses_a_fresh_nonce(string plaintext)
    {
        var (_, cached, _) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);

        var one = await cached.EncryptDataAsync(plaintext, dek, TenantId, 1);
        var two = await cached.EncryptDataAsync(plaintext, dek, TenantId, 1);

        one.Should().NotBe(two);
        Convert.FromBase64String(one).Length.Should().Be(12 + 16 + Encoding.UTF8.GetByteCount(plaintext));
        Convert.FromBase64String(one).AsSpan(0, 12).SequenceEqual(Convert.FromBase64String(two).AsSpan(0, 12)).Should().BeFalse();
    }

    [Fact]
    public async Task Empty_input_is_returned_as_is_by_every_path()
    {
        var (aes, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);

        foreach (IEncryptionService svc in new IEncryptionService[] { aes, cached, legacy })
        {
            (await svc.EncryptDataAsync("", dek, TenantId, 1)).Should().Be("");
            (await svc.DecryptDataAsync("", dek, TenantId, 1)).Should().Be("");
        }
        (await cached.TryDecryptDataAsync("", dek, TenantId, 1)).Should().Be("");
        (await aes.TryDecryptDataAsync("", dek, TenantId, 1)).Should().Be("");
    }

    // ── what is not a ciphertext of the key ───────────────────────────────────

    private static string Plausible(byte[] bytes) => Convert.ToBase64String(bytes);

    public static IEnumerable<object[]> NotCiphertexts()
    {
        yield return new object[] { "plain text with spaces that is certainly long enough" };
        yield return new object[] { "https://example.com/a/very/long/path/that/has/no/spaces/at/all" };
        yield return new object[] { "not-base64-but-forty-plus-chars-without-any-space!!!" };
        yield return new object[] { "QUJD" };                                                       // valid Base64, 3 bytes
        yield return new object[] { Plausible(new byte[27]) };                                       // one byte short of nonce + tag
        yield return new object[] { Plausible(new byte[28]) };                                       // right shape, all zero: tag mismatch
        yield return new object[] { Plausible(Enumerable.Range(0, 80).Select(i => (byte)(i * 7)).ToArray()) };
        yield return new object[] { "AAAA=AAA" };                                                   // padding in the middle
        yield return new object[] { "    " };
    }

    [Theory]
    [MemberData(nameof(NotCiphertexts))]
    public async Task A_string_that_is_not_a_ciphertext_is_a_null_for_Try_and_an_exception_for_Decrypt_exactly_as_before(string notCiphertext)
    {
        var (aes, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);

        (await cached.TryDecryptDataAsync(notCiphertext, dek, TenantId, 1)).Should().BeNull();
        (await aes.TryDecryptDataAsync(notCiphertext, dek, TenantId, 1)).Should().BeNull();
        await cached.Invoking(s => s.DecryptDataAsync(notCiphertext, dek, TenantId, 1)).Should().ThrowAsync<Exception>();
        await aes.Invoking(s => s.DecryptDataAsync(notCiphertext, dek, TenantId, 1)).Should().ThrowAsync<Exception>();
        await legacy.Invoking(s => s.DecryptDataAsync(notCiphertext, dek, TenantId, 1)).Should().ThrowAsync<Exception>("the reference failed too");
    }

    [Fact]
    public async Task Bad_Base64_still_throws_FormatException_from_Decrypt()
    {
        var (_, cached, _) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);

        await cached.Invoking(s => s.DecryptDataAsync("this is not base64!", dek, TenantId, 1)).Should().ThrowAsync<FormatException>();
    }

    [Fact]
    public async Task A_value_sealed_under_another_key_is_a_null_for_Try_and_a_CryptographicException_for_Decrypt()
    {
        var (aes, cached, _) = Create();
        var dekA = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var dekB = await cached.GenerateAndWrapDekAsync(TenantId, 1);            // same tenant and app, a different DEK
        var sealedUnderA = await cached.EncryptDataAsync("secret", dekA, TenantId, 1);

        (await cached.TryDecryptDataAsync(sealedUnderA, dekB, TenantId, 1)).Should().BeNull();
        (await aes.TryDecryptDataAsync(sealedUnderA, dekB, TenantId, 1)).Should().BeNull();
        await cached.Invoking(s => s.DecryptDataAsync(sealedUnderA, dekB, TenantId, 1)).Should().ThrowAsync<CryptographicException>();
        await aes.Invoking(s => s.DecryptDataAsync(sealedUnderA, dekB, TenantId, 1)).Should().ThrowAsync<CryptographicException>();
        (await cached.DecryptDataAsync(sealedUnderA, dekA, TenantId, 1)).Should().Be("secret", "the right key still opens it: a miss poisons nothing");
    }

    [Fact]
    public async Task A_tampered_value_does_not_open()
    {
        var (aes, cached, _) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var bytes = Convert.FromBase64String(await cached.EncryptDataAsync("untouched", dek, TenantId, 1));

        foreach (var position in new[] { 0, 12, 28, bytes.Length - 1 })       // nonce, tag, first and last ciphertext byte
        {
            var copy = (byte[])bytes.Clone();
            copy[position] ^= 0x01;
            var tampered = Convert.ToBase64String(copy);
            (await cached.TryDecryptDataAsync(tampered, dek, TenantId, 1)).Should().BeNull($"byte {position} was changed");
            (await aes.TryDecryptDataAsync(tampered, dek, TenantId, 1)).Should().BeNull();
            await cached.Invoking(s => s.DecryptDataAsync(tampered, dek, TenantId, 1)).Should().ThrowAsync<CryptographicException>();
        }
    }

    [Fact]
    public async Task Base64_wrapped_with_line_breaks_opens_as_it_did_before()
    {
        var (_, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var one = await cached.EncryptDataAsync("wrapped lines of text to make the Base64 long enough to wrap", dek, TenantId, 1);
        var wrapped = string.Join("\r\n", Enumerable.Range(0, (one.Length + 19) / 20).Select(i => one.Substring(i * 20, Math.Min(20, one.Length - i * 20))));

        (await legacy.DecryptDataAsync(wrapped, dek, TenantId, 1)).Should().StartWith("wrapped lines");
        (await cached.DecryptDataAsync(wrapped, dek, TenantId, 1)).Should().StartWith("wrapped lines");
        (await cached.TryDecryptDataAsync(wrapped, dek, TenantId, 1)).Should().StartWith("wrapped lines");
    }

    // ── the format probe ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_probe_accepts_every_real_ciphertext_and_rejects_what_cannot_be_one()
    {
        var (_, cached, _) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        foreach (var n in new[] { 1, 2, 3, 4, 5, 17, 100, 1000 })
            AesGcmCodec.LooksLikeCiphertext(await cached.EncryptDataAsync(new string('x', n), dek, TenantId, 1)).Should().BeTrue($"length {n}");

        AesGcmCodec.LooksLikeCiphertext("").Should().BeFalse();
        AesGcmCodec.LooksLikeCiphertext("QUJD").Should().BeFalse("3 bytes");
        AesGcmCodec.LooksLikeCiphertext(Plausible(new byte[27])).Should().BeFalse("27 bytes");
        AesGcmCodec.LooksLikeCiphertext(Plausible(new byte[28])).Should().BeTrue("28 bytes: the right shape");
        AesGcmCodec.LooksLikeCiphertext("https://example.com/a/very/long/path/that/has/no/spaces/at/all").Should().BeFalse();
        AesGcmCodec.LooksLikeCiphertext(Guid.NewGuid().ToString()).Should().BeFalse();
        AesGcmCodec.LooksLikeCiphertext(new string('A', 38) + "=A").Should().BeFalse("data after padding");
        AesGcmCodec.LooksLikeCiphertext(new string('A', 37) + "===").Should().BeFalse("three padding characters");
    }

    // ── threads and the cipher cache ──────────────────────────────────────────

    [Fact]
    public async Task Concurrent_use_of_many_keys_stays_correct_because_a_cipher_is_never_shared_between_threads()
    {
        var (_, cached, _) = Create();
        var deks = new List<string>();
        for (var app = 1; app <= 8; app++) deks.Add(await cached.GenerateAndWrapDekAsync(TenantId, app));

        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 1500; i++)
            {
                var app = (i + worker) % 8 + 1;
                var text = $"worker {worker} value {i} ✓ {new string('z', i % 40)}";
                var sealedText = await cached.EncryptDataAsync(text, deks[app - 1], TenantId, app);
                var back = await cached.DecryptDataAsync(sealedText, deks[app - 1], TenantId, app);
                if (back != text) failures.Add($"{worker}/{i}");
            }
        })));

        failures.Should().BeEmpty();
    }

    [Fact]
    public async Task More_keys_than_the_per_thread_cache_holds_still_round_trip()
    {
        var (_, cached, legacy) = Create();
        var items = new List<(string Dek, int App, string Cipher)>();
        for (var app = 1; app <= 50; app++)
        {
            var dek = await cached.GenerateAndWrapDekAsync(TenantId, app);
            items.Add((dek, app, await cached.EncryptDataAsync($"value of app {app}", dek, TenantId, app)));
        }

        // Round-robin well past the cache size, three times over, so evicted ciphers are rebuilt.
        for (var pass = 0; pass < 3; pass++)
            foreach (var (dek, app, cipher) in items)
            {
                (await cached.DecryptDataAsync(cipher, dek, TenantId, app)).Should().Be($"value of app {app}");
                (await legacy.DecryptDataAsync(cipher, dek, TenantId, app)).Should().Be($"value of app {app}");
            }
    }

    // ── FieldEncryptionContext ────────────────────────────────────────────────

    private static AppField Field(int fid, string typeCode = "Text") => new() { Id = fid, Fid = fid, Name = $"C_{fid}", TypeCode = typeCode };

    private static Dictionary<string, object?> Row(params (string Col, object? Value)[] cells)
    {
        var row = new Dictionary<string, object?>();
        foreach (var (col, value) in cells) row[col] = value;
        return row;
    }

    [Fact]
    public async Task The_context_decrypts_rows_the_same_whichever_service_it_is_given()
    {
        var (aes, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var otherDek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var fields = new List<AppField> { Field(6), Field(7), Field(8), Field(9, "Reference") };
        var sealed6 = await cached.EncryptDataAsync("Alpha ✓", dek, TenantId, 1);
        var sealed7 = await cached.EncryptDataAsync("42", dek, TenantId, 1);
        var sealedExtra = await cached.EncryptDataAsync("a long value in a column no field maps to", dek, TenantId, 1);
        var foreign = await cached.EncryptDataAsync("sealed under another DEK, long enough to look right", otherDek, TenantId, 1);

        List<Dictionary<string, object?>> Rows() =>
        [
            Row(("f_6", sealed6), ("f_7", sealed7), ("f_8", "legacy plaintext in an encrypted app"), ("f_9", 17L), ("Id", 1L),
                ("Extra", sealedExtra), ("Url", "https://example.com/a/very/long/path/that/has/no/spaces/at/all"), ("Foreign", foreign)),
            Row(("f_6", null), ("f_7", ""), ("f_8", "short"), ("Id", 2L)),
        ];

        var results = new List<List<Dictionary<string, object?>>>();
        foreach (IEncryptionService svc in new IEncryptionService[] { cached, aes, legacy })
        {
            var rows = Rows();
            await FieldEncryptionContext.Create(svc, TenantId, 1, dek, isAppEncrypted: true)
                .DecryptRowsAsync(rows.Cast<IDictionary<string, object?>>(), fields);
            results.Add(rows);
        }

        var first = results[0][0];
        first["f_6"].Should().Be("Alpha ✓");
        first["f_7"].Should().Be("42");
        first["f_8"].Should().Be("legacy plaintext in an encrypted app");
        first["f_9"].Should().Be(17L, "a Reference is never encrypted");
        first["Extra"].Should().Be("a long value in a column no field maps to", "the safety net opens a stray ciphertext");
        first["Url"].Should().Be("https://example.com/a/very/long/path/that/has/no/spaces/at/all");
        first["Foreign"].Should().Be(foreign, "another DEK's ciphertext stays as it was");
        results[0][1]["f_8"].Should().Be("short");

        for (var i = 1; i < results.Count; i++)
            for (var r = 0; r < results[0].Count; r++)
                results[i][r].Should().BeEquivalentTo(results[0][r], $"service #{i}, row {r}");
    }

    [Fact]
    public async Task The_context_asks_the_Try_API_and_never_the_throwing_one_when_the_service_has_it()
    {
        var (_, cached, _) = Create();
        var spy = new SpyService(cached);
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var fields = new List<AppField> { Field(6), Field(8) };
        var row = Row(("f_6", await cached.EncryptDataAsync("Alpha", dek, TenantId, 1)),
                      ("f_8", "legacy plaintext"),
                      ("Url", "https://example.com/a/very/long/path/that/has/no/spaces/at/all"),
                      ("Words", "a sentence with spaces that is more than forty characters long"));

        await FieldEncryptionContext.Create(spy, TenantId, 1, dek, isAppEncrypted: true).DecryptRowAsync(row, fields);

        row["f_6"].Should().Be("Alpha");
        spy.ThrowingCalls.Should().Be(0);
        spy.TryCalls.Should().Be(2, "f_6 and the plain f_8 are asked about; the URL and the sentence are ruled out by their shape, without any crypto");
    }

    [Fact]
    public async Task A_value_that_is_not_a_ciphertext_is_returned_unchanged_by_DecryptValueAsync()
    {
        var (aes, cached, legacy) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var other = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var foreign = await cached.EncryptDataAsync("elsewhere", other, TenantId, 1);
        var mine = await cached.EncryptDataAsync("mine", dek, TenantId, 1);

        foreach (IEncryptionService svc in new IEncryptionService[] { cached, aes, legacy })
        {
            var ctx = FieldEncryptionContext.Create(svc, TenantId, 1, dek, isAppEncrypted: true);
            (await ctx.DecryptValueAsync(mine)).Should().Be("mine");
            (await ctx.DecryptValueAsync("plain")).Should().Be("plain");
            (await ctx.DecryptValueAsync(foreign)).Should().Be(foreign);
            (await ctx.DecryptValueAsync("")).Should().Be("");
        }
    }

    // ── speed (informational: printed; only the allocation drop is asserted) ──

    [Fact]
    public async Task Decrypt_speed_and_allocations_old_path_against_new()
    {
        var (_, cached, _) = Create();
        var dek = await cached.GenerateAndWrapDekAsync(TenantId, 1);
        var rawDek = LegacyService.OldDek(dek, TenantId, 1);
        var sealedValues = new List<string>();
        for (var i = 0; i < 200; i++) sealedValues.Add(await cached.EncryptDataAsync($"Customer {i} ORD{i:000000}", dek, TenantId, 1));
        const int Rounds = 100;                                    // 20,000 values

        // Warm up both.
        foreach (var v in sealedValues)
        {
            await cached.TryDecryptDataAsync(v, dek, TenantId, 1);
            Encoding.UTF8.GetString(LegacyService.OldDecrypt(Convert.FromBase64String(v), rawDek));
        }

        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var r = 0; r < Rounds; r++)
            foreach (var v in sealedValues) Encoding.UTF8.GetString(LegacyService.OldDecrypt(Convert.FromBase64String(v), rawDek));
        sw.Stop();
        var oldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var oldMs = sw.Elapsed.TotalMilliseconds;

        before = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        // The decrypt itself (cached DEK + cached cipher). The service's async wrapper is left out of the byte count: in a Debug
        // build every async call allocates its state machine (~300 B), which says nothing about the decrypt path.
        for (var r = 0; r < Rounds; r++)
            foreach (var v in sealedValues) AesGcmCodec.TryDecryptFromBase64(v, rawDek, out _);
        sw.Stop();
        var newBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var newMs = sw.Elapsed.TotalMilliseconds;

        var count = Rounds * sealedValues.Count;
        output.WriteLine($"hit  old: {oldMs * 1000 / count:F2} us/value, {oldBytes / count} B/value");
        output.WriteLine($"hit  new: {newMs * 1000 / count:F2} us/value, {newBytes / count} B/value");

        // Misses that pass the shape check: old = an exception, new = a caught tag mismatch.
        var misses = Enumerable.Range(0, 2000).Select(i => Convert.ToBase64String(Enumerable.Range(0, 60).Select(b => (byte)(b + i)).ToArray())).ToList();
        sw.Restart();
        foreach (var m in misses) { try { LegacyService.OldDecrypt(Convert.FromBase64String(m), rawDek); } catch (CryptographicException) { } }
        var oldMiss = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        foreach (var m in misses) await cached.TryDecryptDataAsync(m, dek, TenantId, 1);
        var newMiss = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"miss with a valid-looking shape (wrong tag) old: {oldMiss * 1000 / misses.Count:F2} us, new: {newMiss * 1000 / misses.Count:F2} us");

        // Misses ruled out by shape (the common case in the safety net): no crypto at all.
        var junk = Enumerable.Range(0, 2000).Select(i => $"https://example.com/a/very/long/path/that/has/no/spaces/{i}").ToList();
        sw.Restart();
        foreach (var m in junk) { try { LegacyService.OldDecrypt(Convert.FromBase64String(m), rawDek); } catch (FormatException) { } }
        var oldJunk = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        foreach (var m in junk) AesGcmCodec.LooksLikeCiphertext(m);
        var newJunk = sw.Elapsed.TotalMilliseconds;
        output.WriteLine($"miss ruled out by shape old: {oldJunk * 1000 / junk.Count:F2} us, new: {newJunk * 1000 / junk.Count:F3} us");

        newBytes.Should().BeLessThan(oldBytes, "the point is to allocate less per value");
    }
}
