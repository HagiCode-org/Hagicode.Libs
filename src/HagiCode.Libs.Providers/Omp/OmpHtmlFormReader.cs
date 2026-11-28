using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace HagiCode.Libs.Providers.Omp;

/// <summary>
/// Reads the HTML form of an OMP <c>form</c> request as interactive questions. OMP 19 sends the built-in <c>ask</c> tool's
/// questions as one HTML <c>&lt;form&gt;</c>, so a single request can carry several questions. The supported controls are
/// radio groups, checkbox groups of two or more boxes, single and multiple selects, and text inputs and textareas. A hidden,
/// disabled or unnamed control is not a question. Any other control makes the form unreadable, and
/// <see cref="TryRead" /> names it as the reason.
/// </summary>
internal static class OmpHtmlFormReader
{
    private static readonly Regex CommentOrScriptPattern = new(
        "<!--.*?-->|<(script|style)\\b[^>]*>.*?</\\1\\s*>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex FormStartPattern = new("<form\\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FormEndPattern = new("</form\\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TagPattern = new("<(/?)([a-zA-Z][a-zA-Z0-9-]*)((?:\\s[^>]*?)?)\\s*/?>", RegexOptions.Compiled);

    private static readonly Regex AttributePattern = new(
        "([a-zA-Z_:][-a-zA-Z0-9_:.]*)(?:\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'=<>`]+)))?",
        RegexOptions.Compiled);

    private static readonly Regex WhitespacePattern = new("\\s+", RegexOptions.Compiled);

    private static readonly HashSet<string> TextInputTypes = new(StringComparer.Ordinal)
    {
        "text", "search", "email", "url", "tel", "password", "date", "time", "datetime-local", "month", "week"
    };

    private static readonly HashSet<string> IgnoredInputTypes = new(StringComparer.Ordinal)
    {
        "hidden", "submit", "reset", "button", "image"
    };

    /// <summary>
    /// Reads the questions of a form. The first <c>&lt;form&gt;</c> is read (the whole document when there is none).
    /// </summary>
    /// <returns>
    /// <see langword="false" /> with <paramref name="reason" /> when the form has no named control, a control this reader does
    /// not support, two controls of different kinds under one name, or two questions with the same text (answers are keyed by
    /// the question text, so such a form could not be answered unambiguously).
    /// </returns>
    public static bool TryRead(string html, out IReadOnlyList<OmpUserQuestion> questions, out string reason)
    {
        ArgumentNullException.ThrowIfNull(html);
        questions = [];

        var walker = new Walker();
        if (!walker.Scan(FormBody(html), out reason))
        {
            return false;
        }

        return walker.Build(out questions, out reason);
    }

    private static string FormBody(string html)
    {
        var cleaned = CommentOrScriptPattern.Replace(html, string.Empty);
        var start = FormStartPattern.Match(cleaned);
        if (!start.Success)
        {
            return cleaned;
        }

        var body = cleaned[(start.Index + start.Length)..];
        var end = FormEndPattern.Match(body);
        return end.Success ? body[..end.Index] : body;
    }

    private static Dictionary<string, string> ReadAttributes(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in AttributePattern.Matches(text))
        {
            var name = match.Groups[1].Value.ToLowerInvariant();
            var value = match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[4].Success ? match.Groups[4].Value
                : string.Empty;
            attributes.TryAdd(name, WebUtility.HtmlDecode(value));
        }

        return attributes;
    }

    private static string Normalize(string text) => WhitespacePattern.Replace(WebUtility.HtmlDecode(text), " ").Trim();

    private enum FieldKind
    {
        /// <summary>One of several offered values: a radio group or a single select.</summary>
        Choice,

        /// <summary>Several of the offered values: a checkbox group or a multiple select.</summary>
        Multi,

        /// <summary>Free text: a text input or a textarea.</summary>
        Text
    }

    private sealed class Field(string name, FieldKind kind, bool isSelect, string? legend)
    {
        public string Name { get; } = name;

        public FieldKind Kind { get; } = kind;

        /// <summary>Whether the control is a select. A checkbox group needs two boxes, a select may offer one option.</summary>
        public bool IsSelect { get; } = isSelect;

        /// <summary>The legend of the enclosing fieldset when the field was first seen.</summary>
        public string? Legend { get; } = legend;

        /// <summary>The text of the label that wraps the control, when it has one.</summary>
        public string? LabelText { get; set; }

        public List<OptionField> Options { get; } = [];
    }

    private sealed class OptionField(string value)
    {
        public string Value { get; } = value;

        public string Description { get; set; } = string.Empty;
    }

    private sealed class LabelScope
    {
        public StringBuilder Text { get; } = new();

        public List<OptionField> Options { get; } = [];

        /// <summary>The controls the label wraps whose question text is the label's text.</summary>
        public List<Field> LabelledFields { get; } = [];
    }

    private sealed class OpenOptionElement(Field select, string? value, bool disabled)
    {
        public Field Select { get; } = select;

        public string? Value { get; } = value;

        public bool Disabled { get; } = disabled;

        public StringBuilder Text { get; } = new();
    }

    private sealed class Walker
    {
        private readonly List<Field> _fields = [];
        private readonly Dictionary<string, Field> _byName = new(StringComparer.Ordinal);
        private readonly List<string?> _fieldsetLegends = [];
        private readonly List<LabelScope> _labels = [];
        private StringBuilder? _legend;
        private Field? _select;
        private OpenOptionElement? _openOption;
        private bool _skipText;

        // Text inside a select is its options, never the text of an enclosing label.
        private bool _inSelect;

        public bool Scan(string body, out string reason)
        {
            var position = 0;
            foreach (Match tag in TagPattern.Matches(body))
            {
                AppendText(body[position..tag.Index]);
                position = tag.Index + tag.Length;
                if (!HandleTag(tag, out reason))
                {
                    return false;
                }
            }

            AppendText(body[position..]);
            FinishOption();
            reason = string.Empty;
            return true;
        }

        public bool Build(out IReadOnlyList<OmpUserQuestion> questions, out string reason)
        {
            questions = [];
            reason = string.Empty;
            if (_fields.Count == 0)
            {
                reason = "the form has no named control";
                return false;
            }

            var built = new List<OmpUserQuestion>(_fields.Count);
            var texts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in _fields)
            {
                var options = field.Options
                    .Select(static option => new OmpUserQuestionOption(option.Value, option.Description))
                    .ToArray();
                string text;
                bool multi;
                switch (field.Kind)
                {
                    case FieldKind.Text:
                        text = field.LabelText ?? field.Legend ?? field.Name;
                        multi = false;
                        break;
                    case FieldKind.Choice:
                        if (options.Length == 0)
                        {
                            reason = $"the choice control named \"{field.Name}\" has no options";
                            return false;
                        }

                        text = field.LabelText ?? field.Legend ?? field.Name;
                        multi = false;
                        break;
                    default:
                        if (!field.IsSelect && options.Length < 2)
                        {
                            reason = $"the checkbox named \"{field.Name}\" is alone; only checkbox groups of two or more are supported";
                            return false;
                        }

                        if (options.Length == 0)
                        {
                            reason = $"the select named \"{field.Name}\" has no options";
                            return false;
                        }

                        text = field.LabelText ?? field.Legend ?? field.Name;
                        multi = true;
                        break;
                }

                if (!texts.Add(text))
                {
                    reason = $"two questions have the same text \"{text}\", so their answers could not be told apart";
                    return false;
                }

                built.Add(new OmpUserQuestion(field.Name, text, string.Empty, multi, options));
            }

            questions = built;
            return true;
        }

        private bool HandleTag(Match tag, out string reason)
        {
            reason = string.Empty;
            var closing = tag.Groups[1].Length > 0;
            var name = tag.Groups[2].Value.ToLowerInvariant();
            var attributes = closing ? new Dictionary<string, string>(StringComparer.Ordinal) : ReadAttributes(tag.Groups[3].Value);

            switch (name)
            {
                case "fieldset":
                    if (closing)
                    {
                        if (_fieldsetLegends.Count > 0)
                        {
                            _fieldsetLegends.RemoveAt(_fieldsetLegends.Count - 1);
                        }
                    }
                    else
                    {
                        _fieldsetLegends.Add(null);
                    }

                    return true;

                case "legend":
                    if (closing)
                    {
                        if (_legend is not null && _fieldsetLegends.Count > 0)
                        {
                            _fieldsetLegends[^1] = Normalize(_legend.ToString());
                        }

                        _legend = null;
                    }
                    else
                    {
                        _legend = new StringBuilder();
                    }

                    return true;

                case "label":
                    if (closing)
                    {
                        CloseLabel();
                    }
                    else
                    {
                        _labels.Add(new LabelScope());
                    }

                    return true;

                case "select":
                    FinishOption();
                    if (closing)
                    {
                        _select = null;
                        _inSelect = false;
                        return true;
                    }

                    _inSelect = true;
                    if (!attributes.TryGetValue("name", out var selectName) || selectName.Length == 0)
                    {
                        // An unnamed select never appears, so its options are not questions either.
                        _select = null;
                        return true;
                    }

                    var multiple = attributes.ContainsKey("multiple");
                    _select = GetOrAddField(selectName, multiple ? FieldKind.Multi : FieldKind.Choice, isSelect: true, out reason);
                    if (_select is not null && _labels.Count > 0)
                    {
                        _labels[^1].LabelledFields.Add(_select);
                    }

                    return reason.Length == 0;

                case "option":
                    FinishOption();
                    if (!closing && _select is not null)
                    {
                        _openOption = new OpenOptionElement(
                            _select,
                            attributes.GetValueOrDefault("value"),
                            attributes.ContainsKey("disabled"));
                    }

                    return true;

                case "textarea":
                    if (closing)
                    {
                        _skipText = false;
                        return true;
                    }

                    _skipText = true;
                    if (!attributes.TryGetValue("name", out var areaName) || areaName.Length == 0 || attributes.ContainsKey("disabled"))
                    {
                        return true;
                    }

                    var area = GetOrAddField(areaName, FieldKind.Text, isSelect: false, out reason);
                    if (area is null)
                    {
                        return false;
                    }

                    if (_labels.Count > 0)
                    {
                        _labels[^1].LabelledFields.Add(area);
                    }

                    return true;

                case "input":
                    return closing || OpenInput(attributes, out reason);

                default:
                    return true;
            }
        }

        private bool OpenInput(Dictionary<string, string> attributes, out string reason)
        {
            reason = string.Empty;
            var type = attributes.GetValueOrDefault("type", "text").ToLowerInvariant();
            if (IgnoredInputTypes.Contains(type)
                || !attributes.TryGetValue("name", out var name)
                || name.Length == 0
                || attributes.ContainsKey("disabled"))
            {
                return true;
            }

            switch (type)
            {
                case "radio":
                    return AddChoice(name, FieldKind.Choice, attributes.GetValueOrDefault("value", "on"), out reason);

                case "checkbox":
                    return AddChoice(name, FieldKind.Multi, attributes.GetValueOrDefault("value", "on"), out reason);
            }

            if (!TextInputTypes.Contains(type))
            {
                reason = $"the form control \"{type}\" named \"{name}\" is not supported";
                return false;
            }

            var field = GetOrAddField(name, FieldKind.Text, isSelect: false, out reason);
            if (field is null)
            {
                return false;
            }

            if (_labels.Count > 0)
            {
                _labels[^1].LabelledFields.Add(field);
            }

            return true;
        }

        private bool AddChoice(string name, FieldKind kind, string value, out string reason)
        {
            var field = GetOrAddField(name, kind, isSelect: false, out reason);
            if (field is null)
            {
                return false;
            }

            var option = new OptionField(value);
            field.Options.Add(option);
            if (_labels.Count > 0)
            {
                _labels[^1].Options.Add(option);
            }

            return true;
        }

        private Field? GetOrAddField(string name, FieldKind kind, bool isSelect, out string reason)
        {
            reason = string.Empty;
            if (_byName.TryGetValue(name, out var existing))
            {
                if (existing.Kind == kind)
                {
                    return existing;
                }

                reason = $"the control name \"{name}\" is used by two kinds of control";
                return null;
            }

            var legend = _fieldsetLegends.Count > 0 ? _fieldsetLegends[^1] : null;
            var field = new Field(name, kind, isSelect, legend);
            _byName[name] = field;
            _fields.Add(field);
            return field;
        }

        private void CloseLabel()
        {
            if (_labels.Count == 0)
            {
                return;
            }

            var scope = _labels[^1];
            _labels.RemoveAt(_labels.Count - 1);
            var text = Normalize(scope.Text.ToString());
            foreach (var option in scope.Options)
            {
                // The visible text is the description; it is left empty when it only repeats the value.
                option.Description = text == option.Value ? string.Empty : text;
            }

            if (text.Length == 0)
            {
                return;
            }

            foreach (var field in scope.LabelledFields)
            {
                field.LabelText ??= text;
            }
        }

        private void FinishOption()
        {
            if (_openOption is null)
            {
                return;
            }

            var element = _openOption;
            _openOption = null;
            var text = Normalize(element.Text.ToString());
            var value = element.Value is null ? text : WebUtility.HtmlDecode(element.Value);
            if (element.Disabled || value.Length == 0)
            {
                // A disabled option never appears, and an empty value is a placeholder rather than a choice.
                return;
            }

            var option = new OptionField(value) { Description = text == value ? string.Empty : text };
            element.Select.Options.Add(option);
        }

        private void AppendText(string text)
        {
            if (text.Length == 0 || _skipText)
            {
                return;
            }

            _legend?.Append(text);
            if (_labels.Count > 0 && !_inSelect)
            {
                _labels[^1].Text.Append(text);
            }

            _openOption?.Text.Append(text);
        }
    }
}
