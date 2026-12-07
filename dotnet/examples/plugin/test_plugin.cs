#:project ../../src/RuleGo/RuleGo.csproj
// Loads components from a plugin assembly at run time and uses them in a chain.
// Port of examples/plugin/test_plugin.go. Build the plugin first:
//   dotnet build my_plugin -o plugin
//   dotnet run test_plugin.cs              (or: dotnet run test_plugin.cs -- path/to/my_plugin.dll)
using System.Runtime.CompilerServices;
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var pluginFile = args.Length > 0 ? args[0] : Path.Combine(SourceDir(), "plugin", "my_plugin.dll");

try { Rules.Registry.Unregister("test"); } catch (RuleGoException) { /* not registered yet */ }
// Loads the assembly into its own collectible AssemblyLoadContext; Unregister("test") removes all of its components.
Rules.Registry.RegisterPlugin("test", pluginFile);

var config = Rules.NewConfig();
var ruleEngine = Rules.New(Str.RandomStr(10), ChainJsonFile, Options.WithConfig(config));

var metaData = Metadata.From(new Dictionary<string, string>());
metaData["productType"] = "test01";
var msg = RuleMsg.New("TEST_MSG_TYPE", DataTypes.Json, metaData, "aa");
await ruleEngine.OnMsgAndWaitAsync(msg,
    Options.WithContext(Context.Background.WithValue("shareKey", "shareValue")),
    Options.OnEnd((ctx, msg, err, _) => Console.WriteLine($"{msg.GetData()} {GoJson.Serialize(msg.Metadata.Values())} {err?.Message}")));

partial class Program
{
    static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    const string ChainJsonFile = """
        {
          "ruleChain": {
            "name": "测试规则链",
            "root": true
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "test/upper",
                "name": "转大写",
                "debugMode": true
              },
              {
                "id": "s2",
                "type": "test/time",
                "name": "增加时间",
                "debugMode": true
              }
            ],
            "connections": [
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "Success"
              }
            ]
          }
        }
        """;
}
