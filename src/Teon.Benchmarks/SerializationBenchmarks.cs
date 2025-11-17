using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Teon;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Teon.Benchmarks;

[MemoryDiagnoser]
public class SerializationBenchmarks
{
    private static readonly string JsonSample = """
    {
      "title":"Hello World",
      "count":42,
      "active":true,
      "nickname":null,
      "user":{"id":123,"profile":{"name":"Ada","skills":null}},
      "users":[
        {"id":1,"name":"Alice","role":"admin","salary":75000},
        {"id":2,"name":"Bob","role":"user","salary":65000},
        {"id":3,"name":"Charlie","role":"user","salary":70000}
      ],
      "tags":["admin","ops","dev"],
      "note":"Hello, world!",
      "warning":"  padded text  "
    }
    """;

    private static readonly string TeonSample = """
    !teon v=1 indent=2 delim=,
    title: Hello World
    count: 42
    active: true
    nickname: null
    user:
      id: 123
      profile:
        name: Ada
        skills: null
    users: [3]{id,name,role,salary}:
      1,Alice,admin,75000
      2,Bob,user,65000
      3,Charlie,user,70000
    tags: [3]: admin,ops,dev
    note: "Hello, world!"
    warning: "  padded text  "
    """;

    private SamplePayload _payload = null!;
    private TeonNode _teonPayload = null!;
    private JsonSerializerOptions _jsonOptions = null!;
    private JsonSerializerSettings _newtonsoftSettings = null!;
    private readonly MemoryStream _teonBuffer = new(capacity: 2048);
    private readonly ArrayBufferWriter<byte> _jsonScratch = new(2048);
    private Utf8JsonWriter _writer = null!;

    [GlobalSetup]
    public void Setup()
    {
        _payload = SamplePayload.Create();
        _teonPayload = _payload.ToTeonNode();
        _jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = null, WriteIndented = false };
        _newtonsoftSettings = new JsonSerializerSettings { Formatting = Formatting.None };
        _writer = new Utf8JsonWriter(_jsonScratch);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _writer?.Dispose();
    }

    [Benchmark]
    public int SystemTextJson_Parse()
    {
        using var document = JsonDocument.Parse(JsonSample);
        return document.RootElement.GetProperty("users").GetArrayLength();
    }

    [Benchmark]
    public int Newtonsoft_Parse()
    {
        var obj = JObject.Parse(JsonSample);
        return obj["users"]!.Count();
    }

    [Benchmark]
    public int Teon_Parse()
    {
        var node = TeonReader.Parse(TeonSample);
        var users = (TeonArray)((TeonObject)node)["users"];
        return users.Count;
    }

    [Benchmark]
    public int Teon_Parse_LowAlloc()
    {
        using var document = TeonJsonLowAlloc.ParseToJsonDocument(TeonSample, reusableBuffer: _jsonScratch);
        return document.RootElement.GetProperty("users").GetArrayLength();
    }

    [Benchmark]
    public int Teon_Parse_LowAlloc_ReusedWriter()
    {
        using var document = TeonJsonLowAlloc.ParseToJsonDocument(TeonSample, _writer, _jsonScratch);
        return document.RootElement.GetProperty("users").GetArrayLength();
    }

    [Benchmark]
    public int SystemTextJson_Serialize()
    {
        var json = JsonSerializer.Serialize(_payload, _jsonOptions);
        return json.Length;
    }

    [Benchmark]
    public int Newtonsoft_Serialize()
    {
        var json = JsonConvert.SerializeObject(_payload, _newtonsoftSettings);
        return json.Length;
    }

    [Benchmark]
    public long Teon_Serialize()
    {
        _teonBuffer.SetLength(0);
        TeonWriter.WriteAsync(_teonPayload, _teonBuffer).GetAwaiter().GetResult();
        return _teonBuffer.Length;
    }

    private sealed record SamplePayload(
        string Title,
        int Count,
        bool Active,
        string? Nickname,
        SampleUserInfo User,
        List<SampleUserRecord> Users,
        List<string> Tags,
        string Note,
        string Warning)
    {
        public static SamplePayload Create() => new(
            Title: "Hello World",
            Count: 42,
            Active: true,
            Nickname: null,
            User: new SampleUserInfo(123, new SampleProfile("Ada", null)),
            Users: new List<SampleUserRecord>
            {
                new(1, "Alice", "admin", 75000),
                new(2, "Bob", "user", 65000),
                new(3, "Charlie", "user", 70000)
            },
            Tags: new List<string> { "admin", "ops", "dev" },
            Note: "Hello, world!",
            Warning: "  padded text  "
        );

        public TeonNode ToTeonNode()
        {
            var root = new TeonObject();
            root.Add("title", new TeonString(Title));
            root.Add("count", new TeonNumber(Count));
            root.Add("active", Active ? TeonBoolean.True : TeonBoolean.False);
            root.Add("nickname", Nickname is null ? TeonNull.Instance : new TeonString(Nickname));

            var userObj = new TeonObject();
            userObj.Add("id", new TeonNumber(User.Id));
            var profile = new TeonObject();
            profile.Add("name", new TeonString(User.Profile.Name));
            profile.Add("skills", User.Profile.Skills is null ? TeonNull.Instance : new TeonString(User.Profile.Skills));
            userObj.Add("profile", profile);
            root.Add("user", userObj);

            var usersArray = new TeonArray();
            foreach (var u in Users)
            {
                var row = new TeonObject();
                row.Add("id", new TeonNumber(u.Id));
                row.Add("name", new TeonString(u.Name));
                row.Add("role", new TeonString(u.Role));
                row.Add("salary", new TeonNumber(u.Salary));
                usersArray.Add(row);
            }
            root.Add("users", usersArray);

            var tagsArray = new TeonArray();
            foreach (var tag in Tags)
            {
                tagsArray.Add(new TeonString(tag));
            }
            root.Add("tags", tagsArray);

            root.Add("note", new TeonString(Note));
            root.Add("warning", new TeonString(Warning));
            return root;
        }
    }

    private sealed record SampleUserInfo(int Id, SampleProfile Profile);

    private sealed record SampleProfile(string Name, string? Skills);

    private sealed record SampleUserRecord(int Id, string Name, string Role, int Salary);
}
