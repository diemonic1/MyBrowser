using System.Globalization;
using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

/// <summary>
/// Examples shared with Android (docs/sync-vectors.json): both programs must compute the same, otherwise devices will not understand each other.
/// A check failing after a sync change means the protocol itself changed (docs/SYNC.md), not that "the example is outdated".
/// </summary>
public class SyncVectorsTests
{
    private static readonly JsonObject Vectors = Read();
    private static readonly byte[] Key = Convert.FromHexString(Vectors["deriveKey"]!["keyHex"]!.ToString());

    private static JsonObject Read()
    {
        using var s = typeof(SyncVectorsTests).Assembly.GetManifestResourceStream("sync-vectors.json")!;
        return JsonNode.Parse(s)!.AsObject();
    }

    private static string S(JsonNode? n) => n!.GetValue<string>();

    [Fact]
    public void Key_from_password()
    {
        var v = Vectors["deriveKey"]!;
        Assert.Equal(Key, SyncCrypto.DeriveKey(S(v["password"]), S(v["bucket"]), S(v["folder"])));
        Assert.Equal(Key, SyncCrypto.DeriveKey(S(v["password"]).Replace("Ⅳ", "IV"), S(v["bucket"]), S(v["folder"]))); // one and the same password by NFKC
    }

    [Fact]
    public void Hash() => Assert.Equal(S(Vectors["hash"]!["value"]), SyncCrypto.Hash(TestData.Bytes(S(Vectors["hash"]!["utf8"]))));

    [Fact]
    public void Files_in_the_cloud()
    {
        var all = Vectors["sealedFiles"]!.AsArray();
        Assert.Equal(2, all.Count);
        foreach (var v in all)
        {
            var (name, plain, file) = (S(v!["name"]), S(v["plainUtf8"]), Convert.FromBase64String(S(v["base64"])));
            Assert.Equal(plain, Encoding.UTF8.GetString(SyncCrypto.Open(Key, name, file)));
            Assert.Throws<SyncPasswordException>(() => SyncCrypto.Open(Key, name + "2", file)); // one file cannot be substituted with another
            Assert.Throws<SyncPasswordException>(() => SyncCrypto.Open(new byte[32], name, file));
            var spoiled = (byte[])file.Clone();
            spoiled[40]++;
            Assert.Throws<SyncPasswordException>(() => SyncCrypto.Open(Key, name, spoiled));
            Assert.Throws<InvalidDataException>(() => SyncCrypto.Open(Key, name, file[..20]));
            var ours = SyncCrypto.Seal(Key, name, TestData.Bytes(plain));
            Assert.Equal(plain, Encoding.UTF8.GetString(SyncCrypto.Open(Key, name, ours)));
            Assert.NotEqual(ours, SyncCrypto.Seal(Key, name, TestData.Bytes(plain))); // the cipher is different every time
        }
    }

    [Fact]
    public void Password_protected_profile()
    {
        var v = Vectors["passwordProfile"]!;
        var crypto = v["crypto"].Deserialize<ProfileCrypto>()!;
        var key = ProfileVault.Unlock(crypto, S(v["password"]))!;
        Assert.Equal(S(v["privateKeyPkcs8Sha256Hex"]), Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant());
        var content = SyncCrypto.Open(Key, S(v["name"]), Convert.FromBase64String(S(v["base64"])));
        Assert.Equal(1, content[0]);
        Assert.Equal(S(v["plainUtf8"]), Encoding.UTF8.GetString(ProfileVault.OpenBytes(content[1..], key)));
    }

    [Fact]
    public void S3_request_signature()
    {
        var v = Vectors["s3Requests"]!;
        using var client = new S3Client(S(v["endpoint"]), S(v["region"]), "test-bucket", S(v["accessKey"]), S(v["secretKey"]));
        var all = v["requests"]!.AsArray();
        Assert.Equal(3, all.Count);
        foreach (var r in all)
        {
            var url = S(r!["url"]);
            var query = url.Contains('?') ? new SortedDictionary<string, string>(StringComparer.Ordinal) { ["prefix"] = "mybrowser/devices/", ["list-type"] = "2" } : null;
            var at = DateTime.ParseExact(S(r["headers"]!["x-amz-date"]), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            using var made = client.Build(new HttpMethod(S(r["method"])), S(r["key"]), query, r["bodyUtf8"] is { } b ? TestData.Bytes(S(b)) : null, null, at);
            Assert.Equal(url, made.RequestUri!.AbsoluteUri);
            foreach (var (name, value) in r["headers"]!.AsObject()) Assert.Equal(S(value), made.Headers.GetValues(name).Single());
        }
    }

    [Fact]
    public void Ids_of_old_history_entries()
    {
        var v = Vectors["legacyHistoryId"]!;
        var time = DateTime.Parse(S(v["utc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        Assert.Equal(v["ticks"]!.GetValue<long>(), time.Ticks);
        Assert.Equal(S(v["id"]), HistoryEntry.LegacyId(S(v["url"]), time));
    }

    [Fact]
    public void Profile_color()
    {
        var v = Vectors["profileColor"]!;
        Assert.Equal(v["palette"]!.AsArray().Select(S), ProfileColor.Palette);
        Assert.All(v["defaults"]!.AsArray(), x => Assert.Equal((S(x!["hashHex"]), S(x["color"])), (ProfileColor.HashOf(S(x["id"])).ToString("x8"), ProfileColor.Default(S(x["id"])))));
        Assert.All(v["records"]!.AsArray(), x => Assert.Equal(x!["color"]?.ToString(), ProfileColor.Read(x["value"]!.ToJsonString())));
    }

    [Fact]
    public void Main_profile_name()
    {
        var v = Vectors["mainName"]!;
        Assert.Equal(MainName.Record, S(v["key"]));
        Assert.Equal(v["words"]!.AsArray().Select(S), MainName.Words);
        try
        {
            foreach (var x in v["shown"]!.AsArray())
                foreach (var language in new[] { "ru", "en" })
                {
                    L.Use(language);
                    Assert.Equal(S(x![language]), new ProfileInfo { Id = "default", IsDefault = true, Name = S(x["name"]), TypedName = x["typed"]?.ToString() }.Name);
                }
        }
        finally { L.Use("ru"); }
        Assert.All(v["records"]!.AsArray(), x => Assert.Equal(x!["name"]?.ToString(), MainName.Read(x["value"]?.ToJsonString() ?? "null")));
        foreach (var x in v["join"]!.AsArray())
        {
            var state = new SyncState();
            var local = x!["local"]!.AsObject().ToDictionary(l => l.Key, l => l.Value!.ToJsonString(SyncProfile.Json));
            var now = x["now"]!.GetValue<long>();
            state.Diff(local, now, S(x["device"]), join: true);
            state.Merge(Items(x["remote"]), now);
            MainName.KeepTyped(state, local, now, S(x["device"]));
            Same(x["result"], state);
        }
    }

    [Fact]
    public void Profile_fields_are_merged_separately()
    {
        foreach (var x in Vectors["profileFields"]!["cases"]!.AsArray())
        {
            var (state, now, me) = (new SyncState { Items = Items(x!["state"]) }, x["now"]!.GetValue<long>(), S(x["device"]));
            var before = ProfileRecords.Before(state);
            state.Diff(x["local"]!.AsObject().ToDictionary(l => l.Key, l => l.Value!.ToJsonString(SyncProfile.Json)), now, me, join: false);
            var edits = ProfileRecords.Edits(state, before);
            MainName.Retype(state, edits, me);
            var documents = x["documents"]!.AsArray().Select(Items).ToList();
            foreach (var d in documents) state.Merge(d, now);
            ProfileRecords.MergeFields(state, edits, documents, now, me);
            Same(x["result"], state);
        }
    }

    public static TheoryData<string> Names(string part)
    {
        var data = new TheoryData<string>();
        foreach (var v in Vectors[part]!.AsArray()) data.Add(S(v!["name"]));
        return data;
    }

    private static JsonNode Case(string part, string name) => Vectors[part]!.AsArray().Single(v => S(v!["name"]) == name)!;
    private static Dictionary<string, SyncItem> Items(JsonNode? n) => n.Deserialize<Dictionary<string, SyncItem>>(SyncProfile.Json)!;

    /// <summary>Everything is compared, local marks included: an extra one is an error too.</summary>
    private static void Same(JsonNode? expected, SyncState state)
    {
        var got = JsonSerializer.SerializeToNode(state.Items, SyncProfile.Json);
        Assert.True(JsonNode.DeepEquals(expected, got), $"Expected: {expected!.ToJsonString()}\nGot: {got!.ToJsonString()}");
    }

    [Theory, MemberData(nameof(Names), "diff")]
    public void What_changed_on_the_device(string name)
    {
        var v = Case("diff", name);
        var state = new SyncState { Items = Items(v["state"]) };
        state.Diff(v["local"]!.AsObject().ToDictionary(x => x.Key, x => x.Value!.ToJsonString(SyncProfile.Json)), v["now"]!.GetValue<long>(), S(v["device"]), v["join"]!.GetValue<bool>());
        Same(v["result"], state);
    }

    [Theory, MemberData(nameof(Names), "merge")]
    public void Merging_with_another_device(string name)
    {
        var v = Case("merge", name);
        var state = new SyncState { Items = Items(v["state"]) };
        state.Merge(Items(v["remote"]), v["now"]!.GetValue<long>());
        Same(v["result"], state);
    }

    [Fact]
    public void All_examples_are_checked() =>
        Assert.Equal(new[] { "about", "deriveKey", "diff", "hash", "legacyHistoryId", "mainName", "merge", "passwordProfile", "profileColor", "profileFields", "s3Requests", "sealedFiles" }, Vectors.Select(v => v.Key).Order(StringComparer.Ordinal));
}
