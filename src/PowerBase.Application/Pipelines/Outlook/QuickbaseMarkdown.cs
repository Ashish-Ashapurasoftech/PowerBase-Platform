using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PowerBase.Application.Pipelines.Outlook;

/// <summary>
/// Quickbase renders a mapped value of an HTML-format field (an Outlook email or calendar event Body) with Python-Markdown
/// (output format "html") before it sends it: plain text becomes "&lt;p&gt;…&lt;/p&gt;", a blank line starts a new paragraph,
/// "**bold**" becomes &lt;strong&gt;, "# Head" &lt;h1&gt;, "- item" a list, "&gt; quote" a blockquote, an indented line code,
/// two trailing spaces a &lt;br&gt;, "&lt;" and "&amp;" are escaped, and block-level HTML at the start of a line passes through
/// as it is (live runs 2026-12-07, see test-data/outlook/qb-outlook-reference.md). This is a port of the parts of Python-Markdown
/// 3 that Quickbase uses (no extensions).
/// </summary>
public static class QuickbaseMarkdown
{
    private const int TAB = 4;
    private const char STX = '\u0002', ETX = '\u0003';

    private static readonly HashSet<string> BlockLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "details", "div", "dl", "fieldset", "figcaption", "figure", "footer", "form",
        "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main", "menu", "nav", "ol", "p", "pre", "section", "table", "ul",
        "canvas", "colgroup", "dd", "body", "dt", "group", "html", "iframe", "li", "legend", "math", "map", "noscript", "output", "object",
        "option", "progress", "script", "style", "summary", "tbody", "td", "textarea", "tfoot", "th", "thead", "tr", "video"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "basefont", "br", "col", "frame", "hr", "img", "input", "isindex", "link", "meta", "param"
    };

    private static readonly HashSet<char> EscapedChars = ['\\', '`', '*', '_', '{', '}', '[', ']', '(', ')', '>', '#', '+', '-', '.', '!'];

    /// <summary>The HTML Quickbase sends for <paramref name="source"/>; "" for blank text.</summary>
    public static string ToHtml(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "";
        return new Converter().Convert(source);
    }

    private sealed class Node
    {
        public Node(string tag) { Tag = tag; }
        public string Tag;
        public string? Text;
        public string? Tail;
        public bool AtomicText;
        public readonly List<Node> Children = [];
        public readonly List<KeyValuePair<string, string>> Attributes = [];
        public Node? Last => Children.Count > 0 ? Children[^1] : null;
        public Node Add(string tag) { var n = new Node(tag); Children.Add(n); return n; }
    }

    private sealed class Converter
    {
        private readonly List<string> _stash = [];
        private readonly Dictionary<string, (string Link, string? Title)> _references = new(StringComparer.Ordinal);
        private readonly Stack<string> _state = new();

        private string Store(string html)
        {
            _stash.Add(html);
            return Placeholder(_stash.Count - 1);
        }

        private static string Placeholder(int i) => $"{STX}wzxhzdk:{i}{ETX}";

        public string Convert(string source)
        {
            // NormalizeWhitespace
            source = source.Replace(STX.ToString(), "").Replace(ETX.ToString(), "");
            source = source.Replace("\r\n", "\n").Replace("\r", "\n") + "\n\n";
            source = ExpandTabs(source);
            source = Regex.Replace(source, @"(?<=\n) +\n", "\n");

            source = ExtractHtmlBlocks(source);

            var root = new Node("div");
            ParseBlocks(root, [.. source.Split("\n\n")]);
            ApplyInline(root);
            Prettify(root);
            var output = Serialize(root);
            output = output["<div>".Length..output.LastIndexOf("</div>", StringComparison.Ordinal)].Trim();
            output = ReplaceRawHtml(output);
            return output.Trim();
        }

        private static string ExpandTabs(string text)
        {
            if (!text.Contains('\t')) return text;
            var sb = new StringBuilder();
            var column = 0;
            foreach (var ch in text)
            {
                if (ch == '\t')
                {
                    var spaces = TAB - column % TAB;
                    sb.Append(' ', spaces);
                    column += spaces;
                }
                else
                {
                    sb.Append(ch);
                    column = ch == '\n' ? 0 : column + 1;
                }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ raw HTML blocks (HtmlBlockPreprocessor)

        private static readonly Regex StartTag = new(@"\G<([a-zA-Z][-.a-zA-Z0-9:_]*)((?:\s+[^\s/>""'=]+(?:\s*=\s*(?:""[^""]*""|'[^']*'|[^\s""'>]+))?)*)\s*(/?)>", RegexOptions.Compiled);
        private static readonly Regex EndTag = new(@"\G</([a-zA-Z][-.a-zA-Z0-9:_]*)\s*>", RegexOptions.Compiled);
        private static readonly Regex Comment = new(@"\G<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

        /// <summary>Block-level HTML that starts a line (up to 3 spaces in) is kept as it is, to its closing tag.</summary>
        private string ExtractHtmlBlocks(string source)
        {
            var clean = new StringBuilder();
            var cache = new StringBuilder();
            var stack = new List<string>();
            var inRaw = false;
            var inTail = false;
            var i = 0;

            bool AtLineStart(int pos)
            {
                var lineStart = source.LastIndexOf('\n', Math.Max(0, pos - 1)) + 1;
                if (pos == 0) return true;
                if (source[pos - 1] == '\n') return true;
                var offset = pos - lineStart;
                return offset <= 3 && source.Substring(lineStart, offset).Trim().Length == 0;
            }

            bool BlankLineFollows(int pos) => Regex.IsMatch(source[pos..], @"^[ \t]*\n[ \t]*\n");

            void EndRaw(int afterPos)
            {
                if (BlankLineFollows(afterPos)) cache.Append('\n');
                else inTail = true;
                inRaw = false;
                clean.Append(Store(cache.ToString()));
                clean.Append("\n\n");
                cache.Clear();
            }

            while (i < source.Length)
            {
                var ch = source[i];
                if (ch == '<')
                {
                    var comment = Comment.Match(source, i);
                    if (comment.Success)
                    {
                        if (inRaw) cache.Append(comment.Value);
                        else if (inTail || AtLineStart(i))
                        {
                            inTail = false;
                            clean.Append('\n');
                            cache.Append(comment.Value);
                            EndRaw(i + comment.Length);
                        }
                        else clean.Append(comment.Value);
                        i += comment.Length;
                        continue;
                    }
                    var start = StartTag.Match(source, i);
                    if (start.Success)
                    {
                        var tag = start.Groups[1].Value.ToLowerInvariant();
                        var selfClosing = start.Groups[3].Value == "/" || VoidTags.Contains(tag);
                        if (inRaw)
                        {
                            cache.Append(start.Value);
                            if (!selfClosing) stack.Add(tag);
                        }
                        else if (BlockLevel.Contains(tag) && (inTail || AtLineStart(i)))
                        {
                            inTail = false;
                            inRaw = true;
                            clean.Append('\n');
                            cache.Append(start.Value);
                            if (selfClosing) EndRaw(i + start.Length);
                            else stack.Add(tag);
                        }
                        else clean.Append(start.Value);
                        i += start.Length;
                        continue;
                    }
                    var end = EndTag.Match(source, i);
                    if (end.Success)
                    {
                        var tag = end.Groups[1].Value.ToLowerInvariant();
                        if (inRaw)
                        {
                            cache.Append(end.Value);
                            var at = stack.LastIndexOf(tag);
                            if (at >= 0) stack.RemoveRange(at, stack.Count - at);
                            if (stack.Count == 0) EndRaw(i + end.Length);
                        }
                        else clean.Append(end.Value);
                        i += end.Length;
                        continue;
                    }
                }
                if (ch == '\n' && inTail) inTail = false;
                if (inRaw) cache.Append(ch); else clean.Append(ch);
                i++;
            }
            if (cache.Length > 0) clean.Append(Store(cache.ToString()));
            return clean.ToString();
        }

        // ------------------------------------------------------------------ block parser

        private bool IsState(string s) => _state.Count > 0 && _state.Peek() == s;

        private void ParseChunk(Node parent, string text) => ParseBlocks(parent, [.. text.Split("\n\n")]);

        private void ParseBlocks(Node parent, List<string> blocks)
        {
            while (blocks.Count > 0)
            {
                var block = blocks[0];
                if (EmptyBlock(parent, blocks)) continue;
                if (ListIndent(parent, blocks)) continue;
                if (CodeBlock(parent, blocks)) continue;
                if (HashHeader(parent, blocks)) continue;
                if (SetextHeader(parent, blocks)) continue;
                if (HorizontalRule(parent, blocks)) continue;
                if (ListBlock(parent, blocks, ordered: true)) continue;
                if (ListBlock(parent, blocks, ordered: false)) continue;
                if (BlockQuote(parent, blocks)) continue;
                if (Reference(blocks)) continue;
                Paragraph(parent, blocks);
                _ = block;
            }
        }

        private bool EmptyBlock(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            if (block.Length != 0 && !block.StartsWith('\n')) return false;
            blocks.RemoveAt(0);
            var filler = "\n\n";
            if (block.Length > 0)
            {
                filler = "\n";
                var rest = block[1..];
                if (rest.Length > 0) blocks.Insert(0, rest);
            }
            var sibling = parent.Last;
            if (sibling is { Tag: "pre" } && sibling.Children.Count > 0 && sibling.Children[0].Tag == "code")
                sibling.Children[0].Text += filler;
            return true;
        }

        private static readonly Regex IndentRe = new(@"^(([ ]{4})+)", RegexOptions.Compiled);

        private bool ListIndent(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            if (!(block.StartsWith(new string(' ', TAB)) && !IsState("detabbed")
                  && (parent.Tag == "li" || (parent.Last is { } last && last.Tag is "ul" or "ol"))))
                return false;
            blocks.RemoveAt(0);
            var (level, sibling) = GetLevel(parent, block);
            block = LooseDetab(block, level);
            _state.Push("detabbed");
            if (parent.Tag == "li")
            {
                if (parent.Last is { Tag: "ul" or "ol" } list) ParseBlocks(list, [block]);
                else ParseBlocks(parent, [block]);
            }
            else if (sibling.Tag == "li") ParseBlocks(sibling, [block]);
            else if (sibling.Children.Count > 0 && sibling.Last!.Tag == "li")
            {
                var item = sibling.Last!;
                if (!string.IsNullOrEmpty(item.Text))
                {
                    var p = new Node("p") { Text = item.Text };
                    item.Text = "";
                    item.Children.Insert(0, p);
                }
                ParseChunk(item, block);
            }
            else
            {
                var li = sibling.Add("li");
                ParseBlocks(li, [block]);
            }
            _state.Pop();
            return true;
        }

        private (int Level, Node Parent) GetLevel(Node parent, string block)
        {
            var m = IndentRe.Match(block);
            var indentLevel = m.Success ? m.Groups[1].Length / TAB : 0;
            var level = IsState("list") ? 1 : 0;
            while (indentLevel > level)
            {
                var child = parent.Last;
                if (child != null && child.Tag is "ul" or "ol" or "li")
                {
                    if (child.Tag is "ul" or "ol") level++;
                    parent = child;
                }
                else break;
            }
            return (level, parent);
        }

        private static string LooseDetab(string text, int level)
        {
            var prefix = new string(' ', TAB * level);
            return string.Join('\n', text.Split('\n').Select(l => l.StartsWith(prefix, StringComparison.Ordinal) ? l[prefix.Length..] : l));
        }

        private static (string Detabbed, string Remainder) Detab(string text)
        {
            var prefix = new string(' ', TAB);
            var lines = text.Split('\n');
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal)) kept.Add(line[TAB..]);
                else if (line.Trim().Length == 0) kept.Add("");
                else break;
            }
            return (string.Join('\n', kept), string.Join('\n', lines.Skip(kept.Count)));
        }

        private static string CodeEscape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        private bool CodeBlock(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            if (!block.StartsWith(new string(' ', TAB), StringComparison.Ordinal)) return false;
            blocks.RemoveAt(0);
            var sibling = parent.Last;
            string rest;
            if (sibling is { Tag: "pre" } && sibling.Children.Count > 0 && sibling.Children[0].Tag == "code")
            {
                var code = sibling.Children[0];
                (block, rest) = Detab(block);
                code.Text = $"{code.Text}\n{CodeEscape(block.TrimEnd())}\n";
            }
            else
            {
                var pre = parent.Add("pre");
                var code = pre.Add("code");
                code.AtomicText = true;
                (block, rest) = Detab(block);
                code.Text = CodeEscape(block.TrimEnd()) + "\n";
            }
            if (rest.Length > 0) blocks.Insert(0, rest);
            return true;
        }

        private static readonly Regex HashHeaderRe = new(@"(?:^|\n)(?<level>#{1,6})(?<header>(?:\\.|[^\\])*?)#*(?:\n|$)", RegexOptions.Compiled);

        private bool HashHeader(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            var m = HashHeaderRe.Match(block);
            if (!m.Success) return false;
            blocks.RemoveAt(0);
            var before = block[..m.Index];
            var after = block[(m.Index + m.Length)..];
            if (before.Length > 0) ParseBlocks(parent, [before]);
            var h = parent.Add("h" + m.Groups["level"].Length);
            h.Text = m.Groups["header"].Value.Trim();
            if (after.Length > 0) blocks.Insert(0, after);
            return true;
        }

        private static readonly Regex SetextRe = new(@"^.*?\n[=-]+[ ]*(\n|$)", RegexOptions.Compiled | RegexOptions.Multiline);

        private bool SetextHeader(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            var m = SetextRe.Match(block);
            if (!m.Success || m.Index != 0) return false;
            blocks.RemoveAt(0);
            var lines = block.Split('\n');
            var h = parent.Add(lines[1].StartsWith('=') ? "h1" : "h2");
            h.Text = lines[0].Trim();
            if (lines.Length > 2) blocks.Insert(0, string.Join('\n', lines.Skip(2)));
            return true;
        }

        private static readonly Regex HrRe = new(@"^[ ]{0,3}(?>(-+[ ]{0,2}){3,}|(_+[ ]{0,2}){3,}|(\*+[ ]{0,2}){3,})[ ]*$", RegexOptions.Compiled | RegexOptions.Multiline);

        private bool HorizontalRule(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            var m = HrRe.Match(block);
            if (!m.Success) return false;
            blocks.RemoveAt(0);
            var pre = block[..m.Index].TrimEnd('\n');
            if (pre.Length > 0) ParseBlocks(parent, [pre]);
            parent.Add("hr");
            var post = block[(m.Index + m.Length)..].TrimStart('\n');
            if (post.Length > 0) blocks.Insert(0, post);
            return true;
        }

        private static readonly Regex OlRe = new(@"^[ ]{0,3}\d+\.[ ]+(.*)", RegexOptions.Compiled);
        private static readonly Regex UlRe = new(@"^[ ]{0,3}[*+-][ ]+(.*)", RegexOptions.Compiled);
        private static readonly Regex ChildRe = new(@"^[ ]{0,3}((\d+\.)|[*+-])[ ]+(.*)", RegexOptions.Compiled);
        private static readonly Regex ListIndentRe = new(@"^[ ]{4,7}((\d+\.)|[*+-])[ ]+.*", RegexOptions.Compiled);

        private bool ListBlock(Node parent, List<string> blocks, bool ordered)
        {
            var block = blocks[0];
            if (!(ordered ? OlRe : UlRe).IsMatch(block)) return false;
            blocks.RemoveAt(0);
            var items = GetItems(block);
            var sibling = parent.Last;
            Node list;
            if (sibling != null && sibling.Tag is "ol" or "ul")
            {
                list = sibling;
                var lastItem = list.Last!;
                if (!string.IsNullOrEmpty(lastItem.Text))
                {
                    var p = new Node("p") { Text = lastItem.Text };
                    lastItem.Text = "";
                    lastItem.Children.Insert(0, p);
                }
                var lastChild = lastItem.Last;
                if (lastChild != null && !string.IsNullOrEmpty(lastChild.Tail))
                {
                    var p = lastItem.Add("p");
                    p.Text = lastChild.Tail.TrimStart();
                    lastChild.Tail = "";
                }
                var li = list.Add("li");
                _state.Push("looselist");
                var first = items[0];
                items.RemoveAt(0);
                ParseBlocks(li, [first]);
                _state.Pop();
            }
            else if (parent.Tag is "ol" or "ul") list = parent;
            else list = parent.Add(ordered ? "ol" : "ul");

            _state.Push("list");
            foreach (var item in items)
            {
                if (item.StartsWith(new string(' ', TAB), StringComparison.Ordinal)) ParseBlocks(list.Last!, [item]);
                else ParseBlocks(list.Add("li"), [item]);
            }
            _state.Pop();
            return true;
        }

        private static List<string> GetItems(string block)
        {
            var items = new List<string>();
            foreach (var line in block.Split('\n'))
            {
                var m = ChildRe.Match(line);
                if (m.Success) items.Add(m.Groups[3].Value);
                else if (ListIndentRe.IsMatch(line))
                {
                    if (items[^1].StartsWith(new string(' ', TAB), StringComparison.Ordinal)) items[^1] = items[^1] + "\n" + line;
                    else items.Add(line);
                }
                else items[^1] = items[^1] + "\n" + line;
            }
            return items;
        }

        private static readonly Regex QuoteRe = new(@"(^|\n)[ ]{0,3}>[ ]?(.*)", RegexOptions.Compiled);

        private bool BlockQuote(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            var m = QuoteRe.Match(block);
            if (!m.Success) return false;
            blocks.RemoveAt(0);
            var before = block[..m.Index];
            ParseBlocks(parent, [before]);
            block = string.Join('\n', block[m.Index..].Split('\n').Select(CleanQuoteLine));
            var sibling = parent.Last;
            var quote = sibling is { Tag: "blockquote" } ? sibling : parent.Add("blockquote");
            _state.Push("blockquote");
            ParseChunk(quote, block);
            _state.Pop();
            return true;
        }

        private static string CleanQuoteLine(string line)
        {
            if (line.Trim() == ">") return "";
            var m = QuoteRe.Match(line);
            return m.Success && m.Index == 0 ? m.Groups[2].Value : line;
        }

        private static readonly Regex ReferenceRe = new(
            @"^[ ]{0,3}\[([^\[\]]*)\]:[ ]*\n?[ ]*([^\s]+)[ ]*(?:\n[ ]*)?(([""'])(.*)\4[ ]*|\((.*)\)[ ]*)?$", RegexOptions.Compiled | RegexOptions.Multiline);

        private bool Reference(List<string> blocks)
        {
            var block = blocks[0];
            var m = ReferenceRe.Match(block);
            if (!m.Success) return false;
            blocks.RemoveAt(0);
            var id = m.Groups[1].Value.Trim().ToLowerInvariant();
            var link = m.Groups[2].Value.TrimStart('<').TrimEnd('>');
            var title = m.Groups[5].Success ? m.Groups[5].Value : m.Groups[6].Success ? m.Groups[6].Value : null;
            _references[id] = (link, title);
            var after = block[(m.Index + m.Length)..];
            if (after.Trim().Length > 0) blocks.Insert(0, after.TrimStart('\n'));
            var before = block[..m.Index];
            if (before.Trim().Length > 0) blocks.Insert(0, before.TrimEnd('\n'));
            return true;
        }

        private void Paragraph(Node parent, List<string> blocks)
        {
            var block = blocks[0];
            blocks.RemoveAt(0);
            if (block.Trim().Length == 0) return;
            if (IsState("list"))
            {
                var sibling = parent.Last;
                if (sibling != null) sibling.Tail = string.IsNullOrEmpty(sibling.Tail) ? "\n" + block : sibling.Tail + "\n" + block;
                else parent.Text = string.IsNullOrEmpty(parent.Text) ? block.TrimStart() : parent.Text + "\n" + block;
            }
            else
            {
                var p = parent.Add("p");
                p.Text = block.TrimStart();
            }
        }

        // ------------------------------------------------------------------ inline patterns (rendered to HTML strings)

        private readonly List<string> _inline = [];

        private string Hold(string html)
        {
            _inline.Add(html);
            return $"{STX}klzzwxh:{_inline.Count - 1}{ETX}";
        }

        private static readonly Regex InlineHold = new($"{STX}klzzwxh:(\\d+){ETX}", RegexOptions.Compiled);

        private void ApplyInline(Node node)
        {
            if (!node.AtomicText && !string.IsNullOrEmpty(node.Text) && node.Tag != "div") node.Text = Inline(node.Text, 0);
            else if (node.Tag == "div" && !string.IsNullOrEmpty(node.Text)) node.Text = Inline(node.Text, 0);
            foreach (var child in node.Children)
            {
                ApplyInline(child);
                if (!string.IsNullOrEmpty(child.Tail)) child.Tail = Inline(child.Tail, 0);
            }
        }

        private delegate string? Pattern(Converter c, string text, ref int index, out int start, out int end);

        /// <summary>Text with the patterns from <paramref name="from"/> on applied; returns HTML (text escaped).</summary>
        private string Inline(string text, int from)
        {
            for (var p = from; p < Patterns.Length; p++) text = ApplyPattern(text, p);
            return Escape(text);
        }

        private string ApplyPattern(string text, int p)
        {
            var sb = new StringBuilder();
            var pos = 0;
            while (pos <= text.Length)
            {
                var index = pos;
                var html = Patterns[p](this, text, ref index, out var start, out var end);
                if (html == null) break;
                sb.Append(text, pos, start - pos);
                sb.Append(Hold(html));
                pos = end;
            }
            if (pos < text.Length) sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        /// <summary>Escapes text for HTML (an entity's "&amp;" stays) and resolves held inline HTML.</summary>
        private string Escape(string text)
        {
            text = Regex.Replace(text, @"&(?!(?:#[0-9]+|#x[0-9a-f]+|[0-9a-z]+);)", "&amp;", RegexOptions.IgnoreCase);
            text = text.Replace("<", "&lt;").Replace(">", "&gt;");
            return Resolve(text);
        }

        private string Resolve(string text)
        {
            for (var guard = 0; guard < 50 && text.Contains(STX + "klzzwxh:"); guard++)
                text = InlineHold.Replace(text, m => _inline[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);
            return text;
        }

        private static string Attr(string value) =>
            Regex.Replace(value, @"&(?!(?:#[0-9]+|#x[0-9a-f]+|[0-9a-z]+);)", "&amp;", RegexOptions.IgnoreCase)
                .Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

        /// <summary>Plain text of already-processed inline text (an attribute value): held HTML is dropped to its text.</summary>
        private string PlainText(string text) => Regex.Replace(Resolve(text), "<[^>]*>", "");

        private static readonly Pattern[] Patterns =
        [
            Backtick, EscapeChar, ReferenceLink, InlineLink, ImageLink, ImageReference, ShortReference, ShortImageReference,
            AutoLink, AutoMail, LineBreak, InlineHtml, Entity, NotStrong, Asterisk, Underscore
        ];

        private const int AFTER_LINK = 4;

        private static readonly Regex BacktickRe = new(@"(?:(?<!\\)((?:\\{2})+)(?=`+)|(?<!\\)(`+)(.+?)(?<!`)\2(?!`))", RegexOptions.Compiled | RegexOptions.Singleline);

        private static string? Backtick(Converter c, string text, ref int index, out int start, out int end)
        {
            var m = BacktickRe.Match(text, index);
            start = end = 0;
            if (!m.Success) return null;
            start = m.Index; end = m.Index + m.Length;
            if (m.Groups[3].Success) return "<code>" + CodeEscape(m.Groups[3].Value.Trim()) + "</code>";
            return new string('\\', m.Groups[1].Length / 2);
        }

        private static readonly Regex EscapeRe = new(@"\\(.)", RegexOptions.Compiled | RegexOptions.Singleline);

        private static string? EscapeChar(Converter c, string text, ref int index, out int start, out int end)
        {
            start = end = 0;
            for (var m = EscapeRe.Match(text, index); m.Success; m = m.NextMatch())
            {
                var ch = m.Groups[1].Value[0];
                if (!EscapedChars.Contains(ch)) continue;
                start = m.Index; end = m.Index + m.Length;
                return ch switch { '<' => "&lt;", '>' => "&gt;", '&' => "&amp;", _ => ch.ToString() };
            }
            return null;
        }

        /// <summary>"[text" from an opening bracket: the text up to its matching "]" (nested brackets allowed).</summary>
        private static (string Text, int End)? BracketText(string data, int open)
        {
            var depth = 1;
            var escaped = false;
            for (var i = open + 1; i < data.Length; i++)
            {
                var ch = data[i];
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '[') depth++;
                else if (ch == ']' && --depth == 0) return (data[(open + 1)..i], i + 1);
            }
            return null;
        }

        private static readonly Regex LinkTail = new(@"\G\(\s*(?:<([^>]*)>|((?:[^\s()]|\([^\s()]*\))*))(?:\s+(?:""(.*?)""|'(.*?)'|\((.*?)\)))?\s*\)", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex RefTail = new(@"\G\s?\[([^\]]*)\]", RegexOptions.Compiled);

        private static string? FindBracket(Converter c, string text, int index, bool image, Func<string, int, int, (string Html, int End)?> build, out int start, out int end)
        {
            start = end = 0;
            for (var i = text.IndexOf(image ? "![" : "[", index, StringComparison.Ordinal); i >= 0; i = text.IndexOf(image ? "![" : "[", i + 1, StringComparison.Ordinal))
            {
                if (!image && i > 0 && text[i - 1] == '!') continue;
                var open = image ? i + 1 : i;
                var result = build(text, open, i);
                if (result == null) continue;
                start = i; end = result.Value.End;
                return result.Value.Html;
            }
            return null;
        }

        private static (string Href, string? Title)? ParseLinkTail(string text, int at, out int end)
        {
            end = 0;
            var m = LinkTail.Match(text, at);
            if (!m.Success) return null;
            end = m.Index + m.Length;
            var href = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            string? title = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Success ? m.Groups[4].Value : m.Groups[5].Success ? m.Groups[5].Value : null;
            return (href, title);
        }

        private string Anchor(string href, string? title, string innerText)
        {
            var sb = new StringBuilder("<a href=\"").Append(Attr(href)).Append('"');
            if (title != null) sb.Append(" title=\"").Append(Attr(title)).Append('"');
            return sb.Append('>').Append(Inline(innerText, AFTER_LINK)).Append("</a>").ToString();
        }

        private string Image(string src, string? title, string alt)
        {
            var sb = new StringBuilder("<img alt=\"").Append(Attr(PlainText(alt))).Append("\" src=\"").Append(Attr(src)).Append('"');
            if (title != null) sb.Append(" title=\"").Append(Attr(title)).Append('"');
            return sb.Append('>').ToString();
        }

        private static string? InlineLink(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, false, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                if (ParseLinkTail(data, t.End, out var e) is not { } link) return null;
                return (c.Anchor(link.Href, link.Title, t.Text), e);
            }, out start, out end);

        private static string? ImageLink(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, true, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                if (ParseLinkTail(data, t.End, out var e) is not { } link) return null;
                return (c.Image(link.Href, link.Title, t.Text), e);
            }, out start, out end);

        private (string Link, string? Title)? Lookup(string id)
        {
            id = Regex.Replace(id.ToLowerInvariant(), @"\s+", " ");
            return _references.TryGetValue(id, out var r) ? r : null;
        }

        private static string? ReferenceLink(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, false, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                var m = RefTail.Match(data, t.End);
                if (!m.Success) return null;
                var id = m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : t.Text;
                if (c.Lookup(id) is not { } r) return null;
                return (c.Anchor(r.Link, r.Title, t.Text), m.Index + m.Length);
            }, out start, out end);

        private static string? ImageReference(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, true, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                var m = RefTail.Match(data, t.End);
                if (!m.Success) return null;
                var id = m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : t.Text;
                if (c.Lookup(id) is not { } r) return null;
                return (c.Image(r.Link, r.Title, t.Text), m.Index + m.Length);
            }, out start, out end);

        private static string? ShortReference(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, false, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                if (c.Lookup(t.Text) is not { } r) return null;
                return (c.Anchor(r.Link, r.Title, t.Text), t.End);
            }, out start, out end);

        private static string? ShortImageReference(Converter c, string text, ref int index, out int start, out int end) =>
            FindBracket(c, text, index, true, (data, open, _) =>
            {
                if (BracketText(data, open) is not { } t) return null;
                if (c.Lookup(t.Text) is not { } r) return null;
                return (c.Image(r.Link, r.Title, t.Text), t.End);
            }, out start, out end);

        private static string? Simple(Regex re, string text, int index, out int start, out int end, Func<Match, string> build)
        {
            var m = re.Match(text, index);
            start = end = 0;
            if (!m.Success) return null;
            start = m.Index; end = m.Index + m.Length;
            return build(m);
        }

        private static readonly Regex AutoLinkRe = new(@"<((?:[Ff]|[Hh][Tt])[Tt][Pp][Ss]?://[^<>]*)>", RegexOptions.Compiled);
        private static readonly Regex AutoMailRe = new(@"<([^<> !]+@[^@<> ]+)>", RegexOptions.Compiled);
        private static readonly Regex LineBreakRe = new(@"  \n", RegexOptions.Compiled);
        private static readonly Regex HtmlRe = new(@"(<(\/?[a-zA-Z][^<>@ ]*( [^<>]*)?|!--(?:(?!<!--|-->).)*--)>)", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex EntityRe = new(@"(&(?:\#[0-9]+|\#x[0-9a-fA-F]+|[a-zA-Z0-9]+);)", RegexOptions.Compiled);
        private static readonly Regex NotStrongRe = new(@"((^|(?<=\s))(\*{1,3}|_{1,3})(?=\s|$))", RegexOptions.Compiled);

        private static string? AutoLink(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(AutoLinkRe, text, index, out start, out end, m => $"<a href=\"{Attr(m.Groups[1].Value)}\">{CodeEscape(m.Groups[1].Value)}</a>");

        private static string? AutoMail(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(AutoMailRe, text, index, out start, out end, m =>
            {
                var email = m.Groups[1].Value;
                if (email.StartsWith("mailto:", StringComparison.Ordinal)) email = email["mailto:".Length..];
                var letters = string.Concat(email.Select(ch => $"&#{(int)ch};"));
                var href = string.Concat(("mailto:" + email).Select(ch => $"&#{(int)ch};"));
                return $"<a href=\"{href}\">{letters}</a>";
            });

        private static string? LineBreak(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(LineBreakRe, text, index, out start, out end, _ => "<br>\n");

        private static string? InlineHtml(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(HtmlRe, text, index, out start, out end, m => m.Groups[1].Value);

        private static string? Entity(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(EntityRe, text, index, out start, out end, m => m.Groups[1].Value);

        private static string? NotStrong(Converter c, string text, ref int index, out int start, out int end) =>
            Simple(NotStrongRe, text, index, out start, out end, m => m.Groups[1].Value);

        private sealed record EmStrong(Regex Re, string Kind, string Tags);

        private static readonly EmStrong[] AsteriskPatterns =
        [
            new(new Regex(@"\G(\*)\1{2}(.+?)\1(.*?)\1{2}", RegexOptions.Compiled | RegexOptions.Singleline), "double", "strong,em"),
            new(new Regex(@"\G(\*)\1{2}(.+?)\1{2}(.*?)\1", RegexOptions.Compiled | RegexOptions.Singleline), "double", "em,strong"),
            new(new Regex(@"\G(\*)\1(?!\1)([^*]+?)\1(?!\1)(.+?)\1{3}", RegexOptions.Compiled | RegexOptions.Singleline), "double2", "strong,em"),
            new(new Regex(@"\G(\*{2})(.+?)\1", RegexOptions.Compiled | RegexOptions.Singleline), "single", "strong"),
            new(new Regex(@"\G(\*)([^\*]+)\1", RegexOptions.Compiled | RegexOptions.Singleline), "single", "em")
        ];

        private static readonly EmStrong[] UnderscorePatterns =
        [
            new(new Regex(@"\G(_)\1{2}(.+?)\1(.*?)\1{2}", RegexOptions.Compiled | RegexOptions.Singleline), "double", "strong,em"),
            new(new Regex(@"\G(_)\1{2}(.+?)\1{2}(.*?)\1", RegexOptions.Compiled | RegexOptions.Singleline), "double", "em,strong"),
            new(new Regex(@"\G(?<!\w)(_)\1(?!\1)(.+?)(?<!\w)\1(?!\1)(.+?)\1{3}(?!\w)", RegexOptions.Compiled | RegexOptions.Singleline), "double2", "strong,em"),
            new(new Regex(@"\G(?<!\w)(_{2})(?!_)(.+?)(?<!_)\1(?!\w)", RegexOptions.Compiled | RegexOptions.Singleline), "single", "strong"),
            new(new Regex(@"\G(?<!\w)(_)(?!_)(.+?)(?<!_)\1(?!\w)", RegexOptions.Compiled | RegexOptions.Singleline), "single", "em")
        ];

        private static string? Asterisk(Converter c, string text, ref int index, out int start, out int end) =>
            c.EmStrongAt(text, index, '*', AsteriskPatterns, 14, out start, out end);

        private static string? Underscore(Converter c, string text, ref int index, out int start, out int end) =>
            c.EmStrongAt(text, index, '_', UnderscorePatterns, 15, out start, out end);

        private string? EmStrongAt(string text, int index, char marker, EmStrong[] patterns, int patternIndex, out int start, out int end)
        {
            start = end = 0;
            for (var i = text.IndexOf(marker, index); i >= 0; i = text.IndexOf(marker, i + 1))
            {
                for (var k = 0; k < patterns.Length; k++)
                {
                    var m = patterns[k].Re.Match(text, i);
                    if (!m.Success || m.Index != i) continue;
                    start = i; end = m.Index + m.Length;
                    var tags = patterns[k].Tags.Split(',');
                    string Sub(string s) => Inline(ApplyEmStrong(s, marker, patterns, k), patternIndex + 1);
                    if (patterns[k].Kind == "single")
                        return $"<{tags[0]}>{Sub(m.Groups[2].Value)}</{tags[0]}>";
                    if (patterns[k].Kind == "double")
                    {
                        var inner = $"<{tags[1]}>{Sub(m.Groups[2].Value)}</{tags[1]}>";
                        var tail = m.Groups[3].Value.Length > 0 ? Sub(m.Groups[3].Value) : "";
                        return $"<{tags[0]}>{inner}{tail}</{tags[0]}>";
                    }
                    // double2: **strong*em***
                    var first = Sub(m.Groups[2].Value);
                    var second = $"<{tags[1]}>{Sub(m.Groups[3].Value)}</{tags[1]}>";
                    return $"<{tags[0]}>{first}{second}</{tags[0]}>";
                }
            }
            return null;
        }

        /// <summary>Nested emphasis inside a matched group (same marker, the same or later pattern).</summary>
        private string ApplyEmStrong(string text, char marker, EmStrong[] patterns, int from)
        {
            var sb = new StringBuilder();
            var pos = 0;
            while (pos < text.Length)
            {
                var i = text.IndexOf(marker, pos);
                if (i < 0) break;
                string? html = null;
                var e = 0;
                for (var k = from; k < patterns.Length && html == null; k++)
                {
                    var m = patterns[k].Re.Match(text, i);
                    if (!m.Success || m.Index != i) continue;
                    var sub = patterns.Skip(k).ToArray();
                    html = EmStrongAt(text, i, marker, sub, marker == '*' ? 14 : 15, out _, out e);
                }
                if (html == null) { sb.Append(text, pos, i + 1 - pos); pos = i + 1; continue; }
                sb.Append(text, pos, i - pos).Append(Hold(html));
                pos = e;
            }
            if (pos < text.Length) sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ prettify + serialize

        private static void Prettify(Node elem)
        {
            const string nl = "\n";
            if (BlockLevel.Contains(elem.Tag) && elem.Tag is not ("code" or "pre"))
            {
                if (string.IsNullOrWhiteSpace(elem.Text) && elem.Children.Count > 0 && BlockLevel.Contains(elem.Children[0].Tag))
                    elem.Text = nl;
                foreach (var child in elem.Children)
                    if (BlockLevel.Contains(child.Tag)) Prettify(child);
                if (string.IsNullOrWhiteSpace(elem.Tail)) elem.Tail = nl;
            }
            if (string.IsNullOrWhiteSpace(elem.Tail)) elem.Tail = nl;
            if (elem.Tag == "pre" && elem.Children.Count > 0 && elem.Children[0].Tag == "code")
            {
                var code = elem.Children[0];
                if (!string.IsNullOrWhiteSpace(code.Text)) code.Text = code.Text!.TrimEnd() + "\n";
            }
        }

        private static string Serialize(Node root)
        {
            var sb = new StringBuilder();
            Write(sb, root);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, Node elem)
        {
            sb.Append('<').Append(elem.Tag);
            foreach (var (k, v) in elem.Attributes) sb.Append(' ').Append(k).Append("=\"").Append(Attr(v)).Append('"');
            sb.Append('>');
            if (VoidTags.Contains(elem.Tag)) return;
            if (!string.IsNullOrEmpty(elem.Text)) sb.Append(elem.Text);
            foreach (var child in elem.Children)
            {
                Write(sb, child);
                if (!string.IsNullOrEmpty(child.Tail)) sb.Append(child.Tail);
            }
            sb.Append("</").Append(elem.Tag).Append('>');
        }

        private static readonly Regex BlockTagStart = new(@"^\<\/?([^ >]+)", RegexOptions.Compiled);

        /// <summary>RawHtmlPostprocessor: a stashed block replaces its "&lt;p&gt;placeholder&lt;/p&gt;", inline ones their placeholder.</summary>
        private string ReplaceRawHtml(string output)
        {
            for (var i = 0; i < _stash.Count; i++)
            {
                var html = _stash[i];
                var ph = Placeholder(i);
                var m = BlockTagStart.Match(html);
                var block = m.Success && ("!?@%".Contains(m.Groups[1].Value[0]) || BlockLevel.Contains(m.Groups[1].Value));
                if (block) output = output.Replace($"<p>{ph}</p>", html);
                output = output.Replace(ph, html);
            }
            return output;
        }
    }
}
