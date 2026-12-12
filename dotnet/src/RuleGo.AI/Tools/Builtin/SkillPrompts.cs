namespace RuleGo.AI.Tools.Builtin;

/// <summary>Prompt texts of the skill tool, generated verbatim from eino adk/middlewares/skill/prompt.go and rulego-components-ai tool/skill/tool.go.</summary>
internal static class SkillPrompts
{
    public const string SystemPrompt =
        "\n"
        + "# Skills System\n"
        + "\n"
        + "**How to Use Skills (Progressive Disclosure):**\n"
        + "\n"
        + "Skills follow a **progressive disclosure** pattern - you see their name and description above, but only read full instructions when needed:\n"
        + "\n"
        + "1. **Recognize when a skill applies**: Check if the user's task matches a skill's description\n"
        + "2. **Read the skill's full instructions**: Use the '{tool_name}' tool to load skill\n"
        + "3. **Follow the skill's instructions**: tool result contains step-by-step workflows, best practices, and examples\n"
        + "4. **Access supporting files**: Skills may include helper scripts, configs, or reference docs - use absolute paths\n"
        + "\n"
        + "**When to Use Skills:**\n"
        + "- User's request matches a skill's domain (e.g., \"research X\" -> web-research skill)\n"
        + "- You need specialized knowledge or structured workflows\n"
        + "- A skill provides proven patterns for complex tasks\n"
        + "\n"
        + "**Executing Skill Scripts:**\n"
        + "Skills may contain Python scripts or other executable files. Always use absolute paths.\n"
        + "\n"
        + "**Example Workflow:**\n"
        + "\n"
        + "User: \"Can you research the latest developments in quantum computing?\"\n"
        + "\n"
        + "1. Check available skills -> See \"web-research\" skill\n"
        + "2. Call '{tool_name}' tool to read the full skill instructions\n"
        + "3. Follow the skill's research workflow (search -> organize -> synthesize)\n"
        + "4. Use any helper scripts with absolute paths\n"
        + "\n"
        + "Remember: Skills make you more capable and consistent. When in doubt, check if a skill exists for the task!\n";

    public const string SystemPromptChinese =
        "\n"
        + "# Skill 系统\n"
        + "\n"
        + "**如何使用 Skill（技能）（渐进式展示）：**\n"
        + "\n"
        + "Skill 遵循**渐进式展示**模式 - 你可以在上方看到 Skill 的名称和描述，但只在需要时才阅读完整说明：\n"
        + "\n"
        + "1. **识别 Skill 适用场景**：检查用户的任务是否匹配某个 Skill 的描述\n"
        + "2. **阅读 Skill 的完整说明**：使用 '{tool_name}' 工具加载 Skill\n"
        + "3. **遵循 Skill 说明操作**：工具结果包含逐步工作流程、最佳实践和示例\n"
        + "4. **访问支持文件**：Skill 可能包含辅助脚本、配置或参考文档 - 使用绝对路径访问\n"
        + "\n"
        + "**何时使用 Skill：**\n"
        + "- 用户请求匹配某个 Skill 的领域（例如\"研究 X\" -> web-research Skill）\n"
        + "- 你需要专业知识或结构化工作流程\n"
        + "- 某个 Skill 为复杂任务提供了经过验证的模式\n"
        + "\n"
        + "**执行 Skill 脚本：**\n"
        + "Skill 可能包含 Python 脚本或其他可执行文件。始终使用绝对路径。\n"
        + "\n"
        + "**示例工作流程：**\n"
        + "\n"
        + "用户：\"你能研究一下量子计算的最新发展吗？\"\n"
        + "\n"
        + "1. 检查可用 Skill -> 发现 \"web-research\" Skill\n"
        + "2. 调用 '{tool_name}' 工具读取完整的 Skill 说明\n"
        + "3. 遵循 Skill 的研究工作流程（搜索 -> 整理 -> 综合）\n"
        + "4. 使用绝对路径运行任何辅助脚本\n"
        + "\n"
        + "记住：Skill 让你更加强大和稳定。如有疑问，请检查是否存在适用于该任务的 Skill！\n";

    public const string ToolDescriptionTemplate =
        "\n"
        + "<available_skills>\n"
        + "{{- range .Matters }}\n"
        + "<skill>\n"
        + "<name>\n"
        + "{{ .Name }}\n"
        + "</name>\n"
        + "<description>\n"
        + "{{ .Description }}\n"
        + "</description>\n"
        + "</skill>\n"
        + "{{- end }}\n"
        + "</available_skills>\n";

    public const string ToolResult =
        "Launching skill: %s\n";

    public const string UserContent =
        "Base directory for this skill: %s\n"
        + "\n"
        + "%s";

    public const string ToolDescBase =
        "Execute a skill within the main conversation\n"
        + "\n"
        + "<skills_instructions>\n"
        + "When users ask you to perform tasks, check if any of the available skills below can help complete the task more effectively. Skills provide specialized capabilities and domain knowledge.\n"
        + "\n"
        + "How to invoke:\n"
        + "- Use the exact string inside <name> tag as the skill name (no arguments)\n"
        + "- Examples:\n"
        + "  - `skill: \"pdf\"` - invoke the pdf skill\n"
        + "  - `skill: \"xlsx\"` - invoke the xlsx skill\n"
        + "  - `skill: \"ms-office-suite:pdf\"` - invoke using fully qualified name\n"
        + "\n"
        + "Important:\n"
        + "- When a skill is relevant, you must invoke this tool IMMEDIATELY as your first action\n"
        + "- NEVER just announce or mention a skill in your text response without actually calling this tool\n"
        + "- This is a BLOCKING REQUIREMENT: invoke the relevant Skill tool BEFORE generating any other response about the task\n"
        + "- Do not invoke a skill that is already running\n"
        + "- Skill content may contain relative paths. Convert them to absolute paths using the base directory provided in the tool result\n"
        + "</skills_instructions>\n"
        + "\n";

    public const string ToolDescBaseChinese =
        "在主对话中执行 Skill（技能）\n"
        + "\n"
        + "<skills_instructions>\n"
        + "当用户要求你执行任务时，检查下方可用 Skill 列表中是否有 Skill 可以更有效地完成任务。Skill 提供专业能力和领域知识。\n"
        + "\n"
        + "如何调用：\n"
        + "- 使用 <name> 标签内的完整字符串作为 Skill 名称（无需其他参数）\n"
        + "- 示例：\n"
        + "  - `skill: \"pdf\"` - 调用 pdf Skill\n"
        + "  - `skill: \"xlsx\"` - 调用 xlsx Skill\n"
        + "  - `skill: \"ms-office-suite:pdf\"` - 使用完全限定名称调用\n"
        + "\n"
        + "重要说明：\n"
        + "- 当 Skill 相关时，你必须立即调用此工具作为第一个动作\n"
        + "- 切勿仅在文本回复中提及 Skill 而不实际调用此工具\n"
        + "- 这是阻塞性要求：在生成任何关于任务的其他响应之前，先调用相关的 Skill 工具\n"
        + "- 仅使用系统提示词中 <available_skills> 列出的 Skill\n"
        + "- 不要调用已经运行中的 Skill\n"
        + "- Skill 内容中可能包含相对路径，需使用工具返回的 base directory 将其转换为绝对路径\n"
        + "</skills_instructions>\n"
        + "\n";

}
