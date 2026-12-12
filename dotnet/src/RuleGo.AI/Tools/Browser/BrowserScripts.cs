namespace RuleGo.AI.Tools.Browser;

/// <summary>
/// Texts and page scripts of the Go browser_use tool, verbatim. Scripts the Go code formats are composite format strings: braces
/// doubled, {0}, {1} where Go has %s, %d.
/// </summary>
internal static class BrowserScripts
{
    public const string ToolDescription = """

A browser automation tool that controls Chrome/Chromium to perform web interactions.
IMPORTANT: This tool launches a real browser. Use it ONLY for:
1. Navigating to websites and interacting with web pages (clicking, typing, scrolling)
2. Extracting content from web pages
3. Web searching and browsing
4. Managing browser tabs

DO NOT use this tool for:
- Image recognition or analysis -> Use your built-in vision/multimodal capabilities directly instead
- Analyzing screenshots or images -> Use your built-in vision/multimodal capabilities directly instead
- Simple URL fetching -> Use appropriate HTTP tools instead

Supported actions:
Navigation:
- 'go_to_url': Go to a specific URL in the current tab
- 'web_search': Search the query in the current tab. If a search tool is configured, it uses the search tool; otherwise, it navigates to a search engine (Google, Baidu, Bing, DuckDuckGo) directly.

Element Interaction:
- 'click_element': Click an element by index
- 'input_text': Input text into a form element
- 'scroll_down'/'scroll_up': Scroll the page (with optional pixel amount)
Content Extraction:
- 'extract_content': Extract page content to retrieve specific information from the page, e.g.all company names, a specific description, links with companies in structured format or simply links
Tab Management:
- 'switch_tab': Switch to a specific tab
- 'open_tab': Open a new tab with a URL
- 'close_tab': Close the current tab
Utility:
- 'wait': Wait for a specified number of seconds

""";

    public const string ExtractContentPrompt = """

Your task is to extract the content of the page. You will be given a page and a goal, and you should extract all relevant information around this goal from the page. If the goal is vague, summarize the page. Respond in json format.
Extraction goal: {goal}

Page content:
{page}

""";

    public static readonly CompositeFormat InputTextScript = CompositeFormat.Parse("""

				(() => {{
					const result = document.evaluate('{0}', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
					const el = result.singleNodeValue;
					if (!el) throw new Error("element not found");
					
					el.focus();
					const target = {1};

					// 特殊处理 SELECT 元素：尝试匹配文本或值
					if (el.tagName === 'SELECT') {{
						const options = Array.from(el.options);
						let found = false;
						
						// 1. 精确匹配 value
						for (let i = 0; i < options.length; i++) {{
							if (options[i].value === target) {{
								el.selectedIndex = i;
								found = true;
								break;
							}}
						}}
						
						// 2. 如果没找到，尝试模糊匹配 text
						if (!found) {{
							const lowerTarget = target.toLowerCase();
							for (let i = 0; i < options.length; i++) {{
								if (options[i].text.toLowerCase().includes(lowerTarget)) {{
									el.selectedIndex = i;
									found = true;
									break;
								}}
							}}
						}}

						if (!found) {{
							// 尝试直接设置值
							el.value = target;
						}}
					}} else {{
						// 普通 Input/Textarea
						el.value = target;
					}}

					el.dispatchEvent(new Event('input', {{ bubbles: true }}));
					el.dispatchEvent(new Event('change', {{ bubbles: true }}));
				}})()
			
""");

    public static readonly CompositeFormat PressEnterScript = CompositeFormat.Parse("""

					(() => {{
						const result = document.evaluate('{0}', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
						const el = result.singleNodeValue;
						if (el) {{
							el.dispatchEvent(new KeyboardEvent('keydown', {{ key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }}));
							el.dispatchEvent(new KeyboardEvent('keypress', {{ key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }}));
							el.dispatchEvent(new KeyboardEvent('keyup', {{ key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }}));
							
							// 尝试提交表单
							if (el.form) {{
								// el.form.submit(); // 直接提交可能绕过验证，暂时注释
							}}
						}}
					}})()
				
""");

    public const string ExtractMarkdownScript = """

				(() => {
					// 辅助函数：转义 Markdown 特殊字符
					function escape(text) {
						return text.replace(/([\\*_{}\[\]()#+\-.!])/g, '\\$1');
					}

					// 递归遍历 DOM 树并生成 Markdown
					function walk(node) {
						let result = "";
						
						// 处理文本节点
						if (node.nodeType === Node.TEXT_NODE) {
							let text = node.textContent.replace(/\s+/g, ' ');
							// 如果父节点是块级元素，则 trim，否则保留空格
							if (['P', 'DIV', 'LI', 'H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'BLOCKQUOTE', 'PRE', 'CODE'].includes(node.parentNode.nodeName)) {
								// text = text.trim(); // 暂时不 trim，保留部分格式
							}
							return text;
						}

						// 忽略注释和不可见元素
						if (node.nodeType !== Node.ELEMENT_NODE) return "";
						const style = window.getComputedStyle(node);
						if (style.display === 'none' || style.visibility === 'hidden') return "";

						// 处理特定标签
						const tagName = node.tagName.toLowerCase();
						
						// 忽略无关标签
						if (['script', 'style', 'noscript', 'svg', 'img', 'video', 'audio', 'iframe', 'link', 'meta'].includes(tagName)) {
							return "";
						}

						// 递归处理子节点
						let childrenMarkdown = "";
						node.childNodes.forEach(child => {
							childrenMarkdown += walk(child);
						});

						// 根据标签类型包装 Markdown
						switch (tagName) {
							case 'h1': return '\n# ' + childrenMarkdown.trim() + '\n\n';
							case 'h2': return '\n## ' + childrenMarkdown.trim() + '\n\n';
							case 'h3': return '\n### ' + childrenMarkdown.trim() + '\n\n';
							case 'h4': return '\n#### ' + childrenMarkdown.trim() + '\n\n';
							case 'h5': return '\n##### ' + childrenMarkdown.trim() + '\n\n';
							case 'h6': return '\n###### ' + childrenMarkdown.trim() + '\n\n';
							case 'p': return '\n' + childrenMarkdown.trim() + '\n\n';
							case 'br': return '\n';
							case 'hr': return '\n---\n';
							case 'b':
							case 'strong': return '**' + childrenMarkdown + '**';
							case 'i':
							case 'em': return '*' + childrenMarkdown + '*';
							case 'a': 
								const href = node.getAttribute('href');
								return href ? '[' + childrenMarkdown + '](' + href + ')' : childrenMarkdown;
							case 'ul': return '\n' + childrenMarkdown + '\n';
							case 'ol': return '\n' + childrenMarkdown + '\n';
							case 'li': return '- ' + childrenMarkdown.trim() + '\n';
							case 'code': return '\x60' + childrenMarkdown + '\x60';
							case 'pre': return '\n\x60\x60\x60\n' + node.innerText + '\n\x60\x60\x60\n\n'; // pre 特殊处理，直接取 innerText
							case 'blockquote': return '\n> ' + childrenMarkdown.trim() + '\n\n';
							case 'div': 
							case 'section':
							case 'article':
							case 'main':
							case 'header':
							case 'footer':
							case 'nav':
								return '\n' + childrenMarkdown + '\n';
							default: return childrenMarkdown;
						}
					}

					return walk(document.body).replace(/\n{3,}/g, '\n\n').trim();
				})()
			
""";

    public static readonly CompositeFormat VisibleIndicesScript = CompositeFormat.Parse("""

		(() => {{
			const xpaths = {0};
			const visibleIndices = [];
			const maxElements = {1};
			
			// 辅助函数：检查元素是否可见
			function isElementVisible(el) {{
				if (!el) return false;
				
				// 检查元素是否在文档中
				if (!document.contains(el)) return false;

				// 检查元素尺寸
				const rect = el.getBoundingClientRect();
				if (rect.width === 0 || rect.height === 0) return false;
				
				// 检查 CSS 样式
				const style = window.getComputedStyle(el);
				if (style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
				
				// 检查是否在 viewport 内（可选，目前只检查是否渲染）
				// const viewHeight = Math.max(document.documentElement.clientHeight, window.innerHeight);
				// if (rect.bottom < 0 || rect.top - viewHeight >= 0) return false;

				return true;
			}}

			for (let i = 0; i < xpaths.length; i++) {{
				if (visibleIndices.length >= maxElements) break;
				
				try {{
					const result = document.evaluate(xpaths[i], document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
					const el = result.singleNodeValue;
					if (isElementVisible(el)) {{
						visibleIndices.push(i);
					}}
				}} catch (e) {{
					// 忽略错误的 XPath
				}}
			}}
			return visibleIndices;
		}})()
	
""");

    public static readonly CompositeFormat InnerTextScript = CompositeFormat.Parse("""

				(() => {{
					const result = document.evaluate('{0}', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
					const el = result.singleNodeValue;
					return el ? (el.innerText || el.textContent || '').trim() : '';
				}})()
			
""");

    public static readonly CompositeFormat SelectOptionsScript = CompositeFormat.Parse("""

				(() => {{
					const result = document.evaluate('{0}', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
					const el = result.singleNodeValue;
					if (!el) return [];
					return Array.from(el.options).map(o => o.text + ' (value=' + o.value + ')');
				}})()
			
""");

    public const string ScrollInfoScript = """

			(() => {
				return {
					scrollHeight: document.documentElement.scrollHeight,
					clientHeight: document.documentElement.clientHeight,
					scrollTop: document.documentElement.scrollTop
				};
			})()
		
""";

    public static readonly CompositeFormat MarkElementsScript = CompositeFormat.Parse("""

		(() => {{
			// 移除之前可能存在的标记
			const oldMarkers = document.querySelectorAll('.eino-element-marker, .eino-element-border');
			oldMarkers.forEach(marker => marker.remove());
			
			// 使用XPath查找元素并添加标记
			const elements = [{0}];
			
			elements.forEach(elem => {{
				try {{
					// 使用XPath查找元素
					const result = document.evaluate(elem.xpath, document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null);
					const el = result.singleNodeValue;
					if (!el) return;
					
					// 创建序号标记
					const marker = document.createElement('div');
					marker.className = 'eino-element-marker';
					marker.textContent = elem.index;
					marker.style.position = 'absolute';
					marker.style.zIndex = '10000';
					marker.style.backgroundColor = '#f44336';
					marker.style.color = 'white';
					marker.style.padding = '1px 4px';
					marker.style.borderRadius = '2px';
					marker.style.fontSize = '8px';
					marker.style.fontWeight = 'bold';
					marker.style.boxShadow = '0 0 2px rgba(0,0,0,0.3)';
					
					// 获取元素位置
					const rect = el.getBoundingClientRect();
					marker.style.top = (window.scrollY + rect.top - 10) + 'px';
					marker.style.left = (window.scrollX + rect.left - 5) + 'px';
					
					// 创建元素边框
					const border = document.createElement('div');
					border.className = 'eino-element-border';
					border.style.position = 'absolute';
					border.style.zIndex = '9999';
					border.style.border = '2px solid #f44336';
					border.style.borderRadius = '3px';
					border.style.pointerEvents = 'none';
					
					// 设置边框位置和大小
					border.style.top = (window.scrollY + rect.top) + 'px';
					border.style.left = (window.scrollX + rect.left) + 'px';
					border.style.width = rect.width + 'px';
					border.style.height = rect.height + 'px';
					
					document.body.appendChild(marker);
					document.body.appendChild(border);
				}} catch (e) {{
					console.error('Error adding marker for element:', e);
				}}
			}});
		}})()
	
""");
}
