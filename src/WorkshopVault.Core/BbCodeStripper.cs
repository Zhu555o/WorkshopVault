using System.Text;
using System.Text.RegularExpressions;

namespace WorkshopVault.Core;

public enum BbCodeBlockKind
{
    Paragraph,
    Heading,
    ListItem,
    Table,
    Image
}

public sealed record BbCodeSpan(string Text, bool Bold = false, bool Strike = false, string? Link = null, int SpoilerGroup = 0);

public sealed record BbCodeBlock(
    BbCodeBlockKind Kind,
    int Level = 0,
    string Marker = "",
    bool IsQuote = false,
    IReadOnlyList<BbCodeSpan>? Spans = null,
    IReadOnlyList<IReadOnlyList<string>>? Rows = null,
    string? Url = null)
{
    public string Text
    {
        get
        {
            if (Spans is not { Count: > 0 }) return "";
            if (Spans.Count == 1) return Spans[0].Text;
            var sb = new StringBuilder();
            foreach (var s in Spans) sb.Append(s.Text);
            return sb.ToString();
        }
    }

    internal bool IsBreak => Kind == BbCodeBlockKind.Paragraph && (Spans == null || Spans.Count == 0);
}

/// <summary>
/// Tolerant Steam Workshop BBCode parser and plain-text stripper, ported from RimArcho's
/// <c>internal/bbcode/bbcode.go</c>. Preserves non-markup brackets like <c>[1.6] Fixed…</c>
/// and <c>[Auto-generated text]: …</c>.
/// </summary>
public static partial class BbCodeStripper
{
    [GeneratedRegex(@"\[(/?)([a-zA-Z0-9*]+)(?:=([^\]]*))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\[/?(?:b|strong|i|em|u|s|strike|h[1-6]|hr|nl|br|spoiler|noparse|code|quote|olist|list|\*|li|url|img|color|size|font|center|table|tr|td|th)(?:=[^\]]*)?\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownMarkupRegex();

    private static readonly HashSet<string> KnownTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "b", "strong", "i", "em", "u", "s", "strike", "h1", "h2", "h3", "h4", "h5", "h6",
        "hr", "nl", "br", "spoiler", "noparse", "code", "quote", "olist", "list", "*", "li",
        "url", "img", "color", "size", "font", "center", "table", "tr", "td", "th"
    };

    /// <summary>
    /// Fast markup-only strip suitable for single-line changelog summaries (keeps inner text
    /// and non-BBCode bracketed prefixes such as <c>[1.6]</c>).
    /// </summary>
    public static string StripMarkup(string? source)
    {
        if (string.IsNullOrEmpty(source)) return "";
        return KnownMarkupRegex().Replace(source, "");
    }

    /// <summary>
    /// Full block-aware conversion to clean plain text for indexing, search, and CLI display.
    /// </summary>
    public static string ToPlainText(string? source)
    {
        if (string.IsNullOrEmpty(source)) return "";
        var blocks = Parse(source);
        var sb = new StringBuilder();
        foreach (var b in blocks)
        {
            var indent = b.IsQuote ? "  " : "";
            switch (b.Kind)
            {
                case BbCodeBlockKind.Paragraph:
                    sb.Append(indent).Append(b.Text).Append('\n');
                    break;
                case BbCodeBlockKind.Heading:
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(indent).Append(b.Text).Append('\n');
                    break;
                case BbCodeBlockKind.ListItem:
                    sb.Append(indent);
                    for (var i = 1; i < b.Level; i++) sb.Append("  ");
                    sb.Append(b.Marker).Append(' ').Append(b.Text).Append('\n');
                    break;
                case BbCodeBlockKind.Table:
                    if (b.Rows != null)
                    {
                        foreach (var row in b.Rows)
                            sb.Append(indent).Append(string.Join(" | ", row)).Append('\n');
                    }
                    break;
                case BbCodeBlockKind.Image:
                    sb.Append(indent).Append("[image: ").Append(b.Url).Append("]\n");
                    break;
            }
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// Returns the first non-empty plain-text line of a changelog entry (stripped of BBCode).
    /// </summary>
    public static string SummaryLine(string? source, int maxLength = 160)
    {
        if (string.IsNullOrWhiteSpace(source)) return "";
        foreach (var line in source.Replace("\r\n", "\n").Split('\n'))
        {
            var cleaned = StripMarkup(line).Trim();
            if (cleaned.Length == 0) continue;
            return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd() + "…";
        }
        return "";
    }

    public static IReadOnlyList<BbCodeBlock> Parse(string? source)
    {
        if (string.IsNullOrEmpty(source)) return [];
        var src = source.Replace("\r\n", "\n");
        var parser = new Parser();
        var pos = 0;

        while (pos < src.Length)
        {
            var m = TagRegex().Match(src, pos);
            if (!m.Success)
            {
                parser.AppendText(src[pos..]);
                break;
            }

            if (m.Index > pos) parser.AppendText(src[pos..m.Index]);
            var closing = m.Groups[1].Value == "/";
            var name = m.Groups[2].Value.ToLowerInvariant();
            var arg = m.Groups[3].Success ? m.Groups[3].Value.Trim('"', '\'', ' ') : "";
            var end = m.Index + m.Length;

            if (!KnownTags.Contains(name))
            {
                // Preserve non-BBCode bracket tokens like [1.6] or [WIP] verbatim.
                parser.AppendText(m.Value);
                pos = end;
                continue;
            }

            if (name == "noparse" && !closing)
            {
                var closeIdx = src.IndexOf("[/noparse]", end, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    parser.AppendText(src[end..closeIdx]);
                    end = closeIdx + "[/noparse]".Length;
                }
            }
            else if (name == "img" && !closing && arg.Length > 0)
            {
                if (src.AsSpan(end).StartsWith("[/img]", StringComparison.OrdinalIgnoreCase))
                    end += "[/img]".Length;
                parser.AddImage(arg);
            }
            else if (name == "img" && !closing)
            {
                var rest = src[end..];
                var closeIdx = rest.IndexOf("[/img]", StringComparison.OrdinalIgnoreCase);
                string url;
                if (closeIdx >= 0)
                {
                    url = rest[..closeIdx];
                    end += closeIdx + "[/img]".Length;
                }
                else
                {
                    var stop = rest.IndexOfAny(['\n', '[']);
                    if (stop < 0) stop = rest.Length;
                    url = rest[..stop];
                    end += stop;
                }
                parser.AddImage(url.Trim());
            }
            else if (name == "code" && !closing)
            {
                var closeIdx = src.IndexOf("[/code]", end, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    parser.AddCode(src[end..closeIdx]);
                    end = closeIdx + "[/code]".Length;
                }
            }
            else
            {
                parser.HandleTag(name, arg, closing);
            }

            pos = end;
        }

        return parser.Finish();
    }

    private sealed class ListFrame(bool ordered)
    {
        public bool Ordered { get; } = ordered;
        public int Count { get; set; }
    }

    private sealed class MutableBlock(BbCodeBlockKind kind, int level = 0, string marker = "", bool quote = false)
    {
        public BbCodeBlockKind Kind { get; set; } = kind;
        public int Level { get; set; } = level;
        public string Marker { get; set; } = marker;
        public bool IsQuote { get; set; } = quote;
        public List<BbCodeSpan> Spans { get; } = [];
        public List<List<string>>? Rows { get; set; }
        public string? Url { get; set; }

        public BbCodeBlock ToImmutable()
        {
            for (var i = Spans.Count - 1; i >= 0; i--)
            {
                if (i == Spans.Count - 1)
                {
                    var trimmed = Spans[i].Text.TrimEnd(' ');
                    Spans[i] = Spans[i] with { Text = trimmed };
                }
            }
            return new BbCodeBlock(
                Kind,
                Level,
                Marker,
                IsQuote,
                Spans.Count > 0 ? Spans.ToArray() : null,
                Rows?.Select(r => (IReadOnlyList<string>)r.ToArray()).ToArray(),
                Url);
        }
    }

    private sealed class Parser
    {
        private readonly List<MutableBlock> _blocks = [];
        private MutableBlock? _current;
        private int _bold;
        private int _strike;
        private int _spoiler;
        private int _spoilerCount;
        private readonly List<string> _links = [];
        private readonly List<ListFrame> _lists = [];
        private int _quote;
        private int _heading;
        private MutableBlock? _table;
        private List<string>? _row;
        private StringBuilder? _cell;

        private MutableBlock EnsureBlock()
        {
            if (_current == null)
            {
                _current = new MutableBlock(
                    _heading > 0 ? BbCodeBlockKind.Heading : BbCodeBlockKind.Paragraph,
                    level: _heading,
                    quote: _quote > 0);
            }
            return _current;
        }

        private void Flush()
        {
            if (_current != null)
            {
                _blocks.Add(_current);
                _current = null;
            }
        }

        public void AppendText(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            if (_table != null)
            {
                if (_cell != null)
                {
                    var words = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length > 0)
                    {
                        if (_cell.Length > 0) _cell.Append(' ');
                        _cell.Append(string.Join(' ', words));
                    }
                }
                return;
            }

            var lines = s.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    var wasEmpty = _current == null || (_current.Spans.Count == 0 && _current.Kind == BbCodeBlockKind.Paragraph);
                    Flush();
                    if (wasEmpty && _lists.Count == 0 && _heading == 0)
                        _blocks.Add(new MutableBlock(BbCodeBlockKind.Paragraph));
                }

                var line = lines[i].Replace('\t', ' ');
                if (string.IsNullOrWhiteSpace(line) && (_current == null || _current.Spans.Count == 0))
                    continue;

                var block = EnsureBlock();
                if (block.Spans.Count == 0) line = line.TrimStart(' ');
                var span = new BbCodeSpan(
                    line,
                    Bold: _bold > 0 || block.Kind == BbCodeBlockKind.Heading,
                    Strike: _strike > 0,
                    Link: _links.Count > 0 ? _links[^1] : null,
                    SpoilerGroup: _spoiler > 0 ? _spoilerCount : 0);

                if (block.Spans.Count > 0)
                {
                    var last = block.Spans[^1];
                    if (last.Bold == span.Bold && last.Strike == span.Strike &&
                        last.Link == span.Link && last.SpoilerGroup == span.SpoilerGroup)
                    {
                        block.Spans[^1] = last with { Text = last.Text + span.Text };
                        continue;
                    }
                }
                block.Spans.Add(span);
            }
        }

        public void AddImage(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            if (_table != null)
            {
                _cell?.Append("[image]");
                return;
            }
            Flush();
            _blocks.Add(new MutableBlock(BbCodeBlockKind.Image, quote: _quote > 0) { Url = url });
        }

        public void AddCode(string code)
        {
            _quote++;
            Flush();
            foreach (var line in code.Trim('\n').Split('\n'))
            {
                var block = new MutableBlock(BbCodeBlockKind.Paragraph, quote: true);
                block.Spans.Add(new BbCodeSpan(line.TrimEnd(' ', '\t')));
                _blocks.Add(block);
            }
            _quote--;
        }

        private void EndTable()
        {
            if (_cell != null)
            {
                (_row ??= []).Add(_cell.ToString().Trim());
                _cell = null;
            }
            if (_row is { Count: > 0 })
            {
                (_table!.Rows ??= []).Add(_row);
                _row = null;
            }
            if (_table?.Rows is { Count: > 0 })
                _blocks.Add(_table);
            _table = null;
        }

        public void HandleTag(string name, string arg, bool closing)
        {
            var delta = closing ? -1 : 1;
            switch (name)
            {
                case "b" or "strong":
                    _bold = Math.Max(0, _bold + delta);
                    break;
                case "strike" or "s":
                    _strike = Math.Max(0, _strike + delta);
                    break;
                case "spoiler":
                    if (closing) _spoiler = Math.Max(0, _spoiler - 1);
                    else
                    {
                        if (_spoiler == 0) _spoilerCount++;
                        _spoiler++;
                    }
                    break;
                case "i" or "u" or "em" or "color" or "size" or "font" or "center":
                    break;
                case "url":
                    if (closing)
                    {
                        if (_links.Count > 0) _links.RemoveAt(_links.Count - 1);
                    }
                    else
                    {
                        _links.Add(arg);
                    }
                    break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    Flush();
                    _heading = closing ? 0 : Math.Min(name[1] - '0', 3);
                    break;
                case "list" or "olist":
                    Flush();
                    if (closing)
                    {
                        if (_lists.Count > 0) _lists.RemoveAt(_lists.Count - 1);
                    }
                    else
                    {
                        _lists.Add(new ListFrame(name == "olist" || arg == "1"));
                    }
                    break;
                case "*" or "li":
                    Flush();
                    if (closing) return;
                    var depth = Math.Max(_lists.Count, 1);
                    var marker = "•";
                    if (_lists.Count > 0)
                    {
                        var frame = _lists[^1];
                        frame.Count++;
                        if (frame.Ordered) marker = frame.Count + ".";
                    }
                    _current = new MutableBlock(BbCodeBlockKind.ListItem, depth, marker, _quote > 0);
                    break;
                case "quote":
                    Flush();
                    _quote = Math.Max(0, _quote + delta);
                    break;
                case "hr":
                    Flush();
                    _blocks.Add(new MutableBlock(BbCodeBlockKind.Paragraph));
                    break;
                case "nl" or "br":
                    Flush();
                    break;
                case "table":
                    Flush();
                    if (closing)
                    {
                        if (_table != null) EndTable();
                    }
                    else if (_table == null)
                    {
                        _table = new MutableBlock(BbCodeBlockKind.Table) { Rows = [] };
                    }
                    break;
                case "tr":
                    if (_table == null) return;
                    if (_cell != null)
                    {
                        (_row ??= []).Add(_cell.ToString().Trim());
                        _cell = null;
                    }
                    if (_row is { Count: > 0 })
                    {
                        (_table.Rows ??= []).Add(_row);
                        _row = null;
                    }
                    break;
                case "td" or "th":
                    if (_table == null) return;
                    if (_cell != null)
                    {
                        (_row ??= []).Add(_cell.ToString().Trim());
                        _cell = null;
                    }
                    if (!closing) _cell = new StringBuilder();
                    break;
            }
        }

        public IReadOnlyList<BbCodeBlock> Finish()
        {
            Flush();
            if (_table != null) EndTable();
            return Tidy(_blocks);
        }

        private static IReadOnlyList<BbCodeBlock> Tidy(List<MutableBlock> raw)
        {
            var outList = new List<BbCodeBlock>(raw.Count);
            foreach (var mb in raw)
            {
                var b = mb.ToImmutable();
                var empty = b.Kind == BbCodeBlockKind.Paragraph && string.IsNullOrWhiteSpace(b.Text);
                if (b.Kind == BbCodeBlockKind.ListItem && string.IsNullOrWhiteSpace(b.Text)) continue;
                if (empty)
                {
                    if (outList.Count == 0 || outList[^1].IsBreak) continue;
                    b = new BbCodeBlock(BbCodeBlockKind.Paragraph);
                }
                outList.Add(b);
            }
            while (outList.Count > 0 && outList[^1].IsBreak)
                outList.RemoveAt(outList.Count - 1);

            var final = new List<BbCodeBlock>(outList.Count);
            for (var i = 0; i < outList.Count; i++)
            {
                var b = outList[i];
                if (b.IsBreak &&
                    ((i > 0 && outList[i - 1].Kind is BbCodeBlockKind.Heading or BbCodeBlockKind.Image) ||
                     (i + 1 < outList.Count && outList[i + 1].Kind is BbCodeBlockKind.Heading or BbCodeBlockKind.Image)))
                    continue;
                final.Add(b);
            }
            return final;
        }
    }
}
