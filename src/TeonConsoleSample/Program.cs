using System.Text;
using System.Text.Json;
using Teon;

const string teonSample = """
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

Console.WriteLine("TEON input:");
Console.WriteLine(teonSample);

var root = TeonReader.Parse(teonSample);
var jsonNode = TeonJson.ToJsonNode(root);

Console.WriteLine();
Console.WriteLine("Equivalent JSON:");
Console.WriteLine(JsonSerializer.Serialize(jsonNode, new JsonSerializerOptions
{
    WriteIndented = true
}));

if (root is TeonObject obj && obj.TryGetValue("users", out var usersNode) &&
    usersNode is TeonArray users && users.Count > 0 &&
    users[0] is TeonObject first && first.TryGetValue("name", out var nameNode) &&
    nameNode is TeonString nameValue &&
    first.TryGetValue("role", out var roleNode) && roleNode is TeonString roleValue)
{
    Console.WriteLine();
    Console.WriteLine($"Parsed {users.Count} users. First user is {nameValue.Value} ({roleValue.Value}).");
}

Console.WriteLine();
Console.WriteLine("Round-tripped TEON:");
using var buffer = new MemoryStream();
await TeonWriter.WriteAsync(root, buffer);
buffer.Position = 0;
Console.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
