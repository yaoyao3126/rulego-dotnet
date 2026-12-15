# AI demos

Three rule chains for the AI components (`RuleGo.AI`), to load into the server. They work with any OpenAI-compatible
API; they were run against DeepSeek.

| File | Chain id | Shows |
|---|---|---|
| `demo-1-llm.json` | `ai_llm_demo` | `ai/llm`: answers `msg.question` in one or two sentences |
| `demo-2-intent.json` | `ai_intent_demo` | `ai/intent`: sends `msg.question` down the `weather`, `translate` or `order` branch, or `Default` when none fits; each branch sets `msg.route` |
| `demo-3-browser-agent.json` | `ai_browser_agent_demo` | `ai/agent` with the `browser_use` tool: opens a page in headless Chromium and answers from it |

The chains read the API settings as `${global.llmUrl}`, `${global.llmKey}` and `${global.llmModel}`, so the key stays out
of the chain files.

## Setup

1. Build the server with the AI components:

   ```sh
   dotnet build src/RuleGo.Server -p:WithAi=true
   ```

2. Put the API settings in the `[global]` section of the server's `config.conf`, and make the file readable only by you
   (`chmod 600 config.conf`) since it now holds the key:

   ```ini
   [global]
   llmUrl = https://api.deepseek.com/v1
   llmModel = deepseek-flash
   llmKey = <your API key>
   ```

3. Start the server and load the chains, either in the editor (`http://localhost:9090/ui/`, 导入应用 → 导入规则链DSL文件)
   or through the API:

   ```sh
   for f in examples/ai_demo/demo-*.json; do
     id=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["ruleChain"]["id"])' "$f")
     curl -X POST --data-binary @"$f" http://localhost:9090/api/v1/rules/$id
   done
   ```

   With `require_auth = true`, add `-H "Authorization: Bearer <apiKey>"` to each `curl`.

The browser agent needs Chromium or Chrome; it is found on the `PATH`, or set `chromeInstancePath` in the tool's
`config`. Its `chromiumFlags` are the ones the demo ran with on a Linux server: `password-store=basic` stops Chromium
waiting 25 s for a keyring service that isn't there, and `no-sandbox` and `disable-gpu` suit a headless machine.

## Running them

In the editor, open a chain and run it with one of the bodies below. From the command line:

```sh
curl -X POST -H "Content-Type: application/json" -d '{"question":"用一句话解释什么是规则引擎？"}' \
  http://localhost:9090/api/v1/rules/ai_llm_demo/execute/TEST
```

| Chain | Body | Result |
|---|---|---|
| `ai_llm_demo` | `{"question": "用一句话解释什么是规则引擎？"}` | a one-sentence answer |
| `ai_intent_demo` | `{"question": "明天上海会下雨吗？"}` | `"route": "weather branch"` |
| | `{"question": "帮我把“早上好”翻译成法语"}` | `"route": "translate branch"` |
| | `{"question": "给我讲个笑话"}` | `"route": "default branch"` |
| `ai_browser_agent_demo` | `{"messages": [{"role": "user", "content": "打开 https://github.com/rulego/rulego ，告诉我页面上显示的最新发布版本号和 star 数，并用一句话概括这个项目。"}]}` | the release and star count from the page, and a summary; about 15 s the first time, then faster, since the server keeps the browser open |
