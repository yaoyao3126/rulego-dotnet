#:project ../../src/RuleGo/RuleGo.csproj
// Insert, query, update and delete rows with the dbClient node, against MySQL.
// Port of examples/db_client/db_client.go. Needs a `users (id, name, age)` table in the `test` database.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
config.OnDebug = (chainId, flowType, nodeId, msg, relationType, err) =>
    config.Logger?.Info($"flowType={flowType},nodeId={nodeId},msgType={msg.Type},data={msg.GetData()},metaData={GoJson.Serialize(msg.Metadata.Values())},relationType={relationType},err={err?.Message}");

var metaData = new Metadata { ["id"] = "1", ["age"] = "18", ["name"] = "test01", ["updateAge"] = "21" };

var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg);

// OnDebug runs in the background, so its last lines can come after the chain has ended.
await Task.Delay(1000);

partial class Program
{
    const string ChainJsonFile = """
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
                "type": "dbClient",
                "name": "插入1条记录",
                "debugMode": true,
                "configuration": {
                  "driverName": "mysql",
                  "dsn": "root:root@tcp(127.0.0.1:3306)/test",
                  "poolSize": 5,
                  "sql": "insert into users (id,name, age) values (?,?,?)",
                  "params": [
                    "${metadata.id}",
                    "${metadata.name}",
                    "${metadata.age}"
                  ]
                }
              },
              {
                "id": "s2",
                "type": "dbClient",
                "name": "查询1条记录",
                "debugMode": true,
                "configuration": {
                  "driverName": "mysql",
                  "dsn": "root:root@tcp(127.0.0.1:3306)/test",
                  "sql": "select * from users where id = ?",
                  "params": [
                    "${metadata.id}"
                  ],
                  "getOne": true
                }
              },
              {
                "id": "s3",
                "type": "dbClient",
                "name": "查询多条记录，参数不使用占位符",
                "debugMode": true,
                "configuration": {
                  "driverName": "mysql",
                  "dsn": "root:root@tcp(127.0.0.1:3306)/test",
                  "sql": "select * from users where age >= 18"
                }
              },
              {
                "id": "s4",
                "type": "dbClient",
                "name": "更新记录，参数使用占位符",
                "debugMode": true,
                "configuration": {
                  "driverName": "mysql",
                  "dsn": "root:root@tcp(127.0.0.1:3306)/test",
                  "sql": "update users set age = ? where id = ?",
                  "params": [
                    "${metadata.updateAge}",
                    "${metadata.id}"
                  ]
                }
              },
              {
                "id": "s5",
                "type": "dbClient",
                "name": "删除记录",
                "debugMode": true,
                "configuration": {
                  "driverName": "mysql",
                  "dsn": "root:root@tcp(127.0.0.1:3306)/test",
                  "sql": "delete from users"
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
                "fromId": "s4",
                "toId": "s5",
                "type": "Success"
              }
            ]
          }
        }
        """;
}
