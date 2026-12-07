#:project ../../src/RuleGo/RuleGo.csproj
// Sends the message to a TCP server with the net node.
// Port of examples/net_node/tcp.go. Start a TCP listener on 127.0.0.1:8888 first, e.g. `nc -lk 8888`.
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
var msg1 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg1, Options.OnEnd((ctx, msg, err, relation) =>
    Console.WriteLine(err is null ? $"{relation}: sent {msg.GetData()}" : $"{relation}: {err.Message}")));

partial class Program
{
    const string ChainJsonFile1 = """
        {
          "ruleChain": {
            "id": "rule01",
            "name": "测试规则链",
            "root": true
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "net",
                "name": "推送数据",
                "configuration": {
                  "protocol": "tcp",
                  "server": "127.0.0.1:8888"
                }
              }
            ],
            "connections": []
          }
        }
        """;
}
