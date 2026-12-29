namespace ClipboardBridge.Core
{
    /// <summary>
    /// 读取 settings.json 前的严格 JSON 语法校验。
    /// DataContractJsonSerializer 对缺少闭合括号等截断内容比较宽容，
    /// 这里先拒绝任何不合法的 JSON，保证“损坏 → 回退默认值”。
    /// </summary>
    internal static class JsonSyntaxValidator
    {
        private const int MaxDepth = 64;

        public static bool IsValid(string text)
        {
            if (text == null)
            {
                return false;
            }

            int pos = 0;
            SkipWhitespace(text, ref pos);
            if (pos >= text.Length)
            {
                return false;
            }

            if (!ParseValue(text, ref pos, 0))
            {
                return false;
            }

            SkipWhitespace(text, ref pos);
            return pos == text.Length;
        }

        private static bool ParseValue(string s, ref int pos, int depth)
        {
            if (depth > MaxDepth || pos >= s.Length)
            {
                return false;
            }

            char c = s[pos];
            switch (c)
            {
                case '{':
                    return ParseObject(s, ref pos, depth);
                case '[':
                    return ParseArray(s, ref pos, depth);
                case '"':
                    return ParseString(s, ref pos);
                case 't':
                    return ParseLiteral(s, ref pos, "true");
                case 'f':
                    return ParseLiteral(s, ref pos, "false");
                case 'n':
                    return ParseLiteral(s, ref pos, "null");
                default:
                    return ParseNumber(s, ref pos);
            }
        }

        private static bool ParseObject(string s, ref int pos, int depth)
        {
            pos++; // '{'
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return true;
            }

            while (true)
            {
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != '"' || !ParseString(s, ref pos))
                {
                    return false;
                }

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != ':')
                {
                    return false;
                }

                pos++;
                SkipWhitespace(s, ref pos);
                if (!ParseValue(s, ref pos, depth + 1))
                {
                    return false;
                }

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                {
                    return false;
                }

                char c = s[pos];
                if (c == ',')
                {
                    pos++;
                    continue;
                }

                if (c == '}')
                {
                    pos++;
                    return true;
                }

                return false;
            }
        }

        private static bool ParseArray(string s, ref int pos, int depth)
        {
            pos++; // '['
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return true;
            }

            while (true)
            {
                SkipWhitespace(s, ref pos);
                if (!ParseValue(s, ref pos, depth + 1))
                {
                    return false;
                }

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                {
                    return false;
                }

                char c = s[pos];
                if (c == ',')
                {
                    pos++;
                    continue;
                }

                if (c == ']')
                {
                    pos++;
                    return true;
                }

                return false;
            }
        }

        private static bool ParseString(string s, ref int pos)
        {
            if (pos >= s.Length || s[pos] != '"')
            {
                return false;
            }

            pos++;
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                {
                    return true;
                }

                if (c == '\\')
                {
                    if (pos >= s.Length)
                    {
                        return false;
                    }

                    char escape = s[pos++];
                    switch (escape)
                    {
                        case '"':
                        case '\\':
                        case '/':
                        case 'b':
                        case 'f':
                        case 'n':
                        case 'r':
                        case 't':
                            break;
                        case 'u':
                            for (int i = 0; i < 4; i++)
                            {
                                if (pos >= s.Length || !IsHexDigit(s[pos]))
                                {
                                    return false;
                                }

                                pos++;
                            }

                            break;
                        default:
                            return false;
                    }
                }
                else if (c < 0x20)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (pos < s.Length && s[pos] == '-')
            {
                pos++;
            }

            if (pos >= s.Length)
            {
                return false;
            }

            if (s[pos] == '0')
            {
                pos++;
            }
            else if (s[pos] >= '1' && s[pos] <= '9')
            {
                pos++;
                while (pos < s.Length && IsDigit(s[pos]))
                {
                    pos++;
                }
            }
            else
            {
                return false;
            }

            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                if (pos >= s.Length || !IsDigit(s[pos]))
                {
                    return false;
                }

                while (pos < s.Length && IsDigit(s[pos]))
                {
                    pos++;
                }
            }

            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
                {
                    pos++;
                }

                if (pos >= s.Length || !IsDigit(s[pos]))
                {
                    return false;
                }

                while (pos < s.Length && IsDigit(s[pos]))
                {
                    pos++;
                }
            }

            return pos > start;
        }

        private static bool ParseLiteral(string s, ref int pos, string literal)
        {
            if (pos + literal.Length > s.Length)
            {
                return false;
            }

            for (int i = 0; i < literal.Length; i++)
            {
                if (s[pos + i] != literal[i])
                {
                    return false;
                }
            }

            pos += literal.Length;
            return true;
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                {
                    pos++;
                }
                else
                {
                    break;
                }
            }
        }

        private static bool IsDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static bool IsHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }
    }
}
