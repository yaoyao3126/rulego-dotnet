#:project ../../src/RuleGo/RuleGo.csproj
// Runs two shell commands on a remote host over SSH and logs their output.
// Port of examples/ssh_node/ssh.go. Change host, username, password and cmd to a machine you can reach.
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
var msg1 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg1);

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
                "type": "ssh",
                "name": "执行shell1",
                "configuration": {
                  "host": "192.168.1.1",
                  "port": 22,
                  "username": "root",
                  "password": "aaaaaa",
                  "cmd": "ls /root"
                }
              },
              {
                "id": "s2",
                "type": "log",
                "name": "打印脚本返回结果",
                "configuration": {
                  "jsScript": "return '执行shell1结果：\\n'+msg+'\\n';"
                }
              },
              {
                "id": "s3",
                "type": "ssh",
                "name": "执行shell2",
                "configuration": {
                  "host": "192.168.1.1",
                  "port": 22,
                  "username": "root",
                  "password": "aaaaaa",
                  "cmd": "sh /root/count.sh lala"
                }
              },
              {
                "id": "s4",
                "type": "log",
                "name": "打印脚本返回结果",
                "configuration": {
                  "jsScript": "return '执行shell2结果：\\n'+msg+'\\n';"
                }
              }
            ],
            "connections": [
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "Success"
              },
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "Failure"
              },
              {
                "fromId": "s2",
                "toId": "s3",
                "type": "Success"
              },
              {
                "fromId": "s3",
                "toId": "s4",
                "type": "Success"
              },
              {
                "fromId": "s3",
                "toId": "s4",
                "type": "Failure"
              }
            ]
          }
        }
        """;
}
