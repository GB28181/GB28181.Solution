using System;
using Newtonsoft.Json.Linq;

namespace VideoVision.Scenes
{
    /// <summary>大模型返回文本的结构化解析：容忍 ```json 代码块、前后说明文字。</summary>
    public static class SceneResultParser
    {
        /// <summary>从模型输出中提取 JSON 文本（对象或数组）；解析失败返回 null。</summary>
        public static string ExtractJsonText(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }
            string text = content.Trim();

            // 1. 直接就是 JSON
            string candidate = Check(text);
            if (candidate != null)
            {
                return candidate;
            }

            // 2. ```json ... ``` 代码块
            int fence = text.IndexOf("```", StringComparison.Ordinal);
            while (fence >= 0)
            {
                int start = text.IndexOf('\n', fence);
                int end = start < 0 ? -1 : text.IndexOf("```", start + 1, StringComparison.Ordinal);
                if (start > 0 && end > start)
                {
                    candidate = Check(text.Substring(start + 1, end - start - 1).Trim());
                    if (candidate != null)
                    {
                        return candidate;
                    }
                }
                fence = text.IndexOf("```", fence + 3, StringComparison.Ordinal);
            }

            // 3. 扫描首个平衡的 { } 或 [ ]
            candidate = Check(FindBalanced(text, '{', '}'));
            if (candidate != null)
            {
                return candidate;
            }
            return Check(FindBalanced(text, '[', ']'));
        }

        private static string Check(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return null;
            }
            try
            {
                JToken.Parse(s);
                return s;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>找出从首个 open 到与之配对的 close 之间的片段（跳过字符串内部括号）。</summary>
        private static string FindBalanced(string text, char open, char close)
        {
            int start = text.IndexOf(open);
            if (start < 0)
            {
                return null;
            }
            int depth = 0;
            bool inString = false;
            bool escape = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (inString)
                {
                    if (escape)
                    {
                        escape = false;
                    }
                    else if (c == '\\')
                    {
                        escape = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }
                if (c == '"')
                {
                    inString = true;
                    continue;
                }
                if (c == open)
                {
                    depth++;
                }
                else if (c == close)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return text.Substring(start, i - start + 1);
                    }
                }
            }
            return null;
        }
    }
}
