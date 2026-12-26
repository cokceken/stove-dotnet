using System.Globalization;
using System.Text;

namespace StoveDotnet.Telemetry;

/// <summary>
/// Renders spans as a tree. A test that polls repeats the same calls hundreds of times, so identical siblings are printed
/// once with a count, and the size is bounded without losing failed spans.
/// </summary>
internal static class TraceTreeRenderer
{
    private const int MaxLines = 300;
    private const int MaxHiddenErrors = 50;

    public static string Render(IReadOnlyList<SpanRecord> spans)
    {
        if (spans.Count == 0)
        {
            return "(no spans received)";
        }

        var ids = spans.Select(s => s.SpanId).ToHashSet(StringComparer.Ordinal);
        var children = spans
            .Where(s => s.ParentSpanId is not null && ids.Contains(s.ParentSpanId))
            .ToLookup(s => s.ParentSpanId!, StringComparer.Ordinal);
        var roots = Collapse(spans.Where(s => s.ParentSpanId is null || !ids.Contains(s.ParentSpanId)), children);

        var output = new Output();
        foreach (var root in roots)
        {
            Append(output, root, prefix: string.Empty, childPrefix: string.Empty);
        }

        return output.ToString();
    }

    /// <summary>Siblings in start order; those with the same text and the same subtree become one node.</summary>
    private static List<Node> Collapse(IEnumerable<SpanRecord> siblings, ILookup<string, SpanRecord> children)
    {
        var nodes = new List<Node>();
        var bySignature = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var span in siblings.OrderBy(s => s.StartTime))
        {
            var node = new Node(span, Collapse(children[span.SpanId], children));
            if (bySignature.TryGetValue(node.Signature, out var same))
            {
                same.Count++;
                same.Shortest = Math.Min(same.Shortest, node.Shortest);
                same.Longest = Math.Max(same.Longest, node.Longest);
            }
            else
            {
                bySignature.Add(node.Signature, node);
                nodes.Add(node);
            }
        }

        return nodes;
    }

    private static void Append(Output output, Node node, string prefix, string childPrefix)
    {
        output.Add(prefix, node);
        for (var i = 0; i < node.Children.Count; i++)
        {
            var last = i == node.Children.Count - 1;
            Append(output, node.Children[i], childPrefix + (last ? "`-- " : "|-- "), childPrefix + (last ? "    " : "|   "));
        }
    }

    private sealed class Node
    {
        private readonly string _start;
        private readonly string _end;

        public Node(SpanRecord span, List<Node> children)
        {
            Children = children;
            IsError = span.IsError;
            Shortest = Longest = span.Duration.TotalMilliseconds;

            var start = new StringBuilder(span.IsError ? "[x] " : "[ok] ").Append(span.Name);
            // Client spans are named after the method only (HTTP semantic conventions); the URL is what tells them apart.
            if (span.Kind == "Client" && span.Attribute("url.full") is string url && !span.Name.Contains(url, StringComparison.Ordinal))
            {
                start.Append(' ').Append(url);
            }

            _start = start.Append(" (").Append(span.Source).Append(", ").Append(span.Kind).Append(", ").ToString();
            _end = "ms)" + Error(span);
            Signature = $"{_start}{_end}{{{string.Concat(children.Select(c => $"{c.Signature}*{c.Count};"))}}}";
        }

        public List<Node> Children { get; }
        public bool IsError { get; }
        public string Signature { get; }
        public int Count { get; set; } = 1;
        public double Shortest { get; set; }
        public double Longest { get; set; }

        public override string ToString()
        {
            var shortest = Shortest.ToString("0.#", CultureInfo.InvariantCulture);
            var longest = Longest.ToString("0.#", CultureInfo.InvariantCulture);
            var duration = shortest == longest ? shortest : $"{shortest}-{longest}";
            return $"{_start}{duration}{_end}{(Count > 1 ? $" x{Count}" : string.Empty)}";
        }

        private static string Error(SpanRecord span)
        {
            if (!span.IsError) return string.Empty;
            var exception = span.Events.FirstOrDefault(e => e.Name == "exception");
            var message = exception?.Attributes.GetValueOrDefault("exception.message") ?? span.StatusMessage;
            // Without an exception event, the runtime's own instrumentation still records error.type.
            var type = exception?.Attributes.GetValueOrDefault("exception.type") ?? span.Attribute("error.type");
            if (message is null && type is null) return string.Empty;
            return $" error: {type}{(type is not null && message is not null ? ": " : string.Empty)}{message}";
        }
    }

    /// <summary>The first lines of the tree. Of the rest only the failed spans are listed, because they explain most.</summary>
    private sealed class Output
    {
        private readonly List<string> _lines = [];
        private readonly List<string> _hiddenErrors = [];
        private int _hidden;

        public void Add(string prefix, Node node)
        {
            if (_lines.Count < MaxLines)
            {
                _lines.Add(prefix + node);
                return;
            }

            _hidden++;
            if (node.IsError) _hiddenErrors.Add("  " + node);
        }

        public override string ToString()
        {
            IEnumerable<string> lines = _lines;
            if (_hidden > 0)
            {
                lines = lines.Append(string.Create(CultureInfo.InvariantCulture, $"({_hidden} more lines not shown, {_hiddenErrors.Count} of them failed)"))
                    .Concat(_hiddenErrors.Take(MaxHiddenErrors));
            }

            return string.Join(Environment.NewLine, lines);
        }
    }
}
