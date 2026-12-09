using System.Globalization;

namespace Watchpoint.Integration.Snmp.Mib;

/// <summary>
/// Parses the SMIv1/SMIv2 subset of C-SNMP §5: modules, imports, OBJECT IDENTIFIER values, OBJECT-TYPE (SYNTAX with enumerations,
/// SEQUENCE OF, INDEX, AUGMENTS), TEXTUAL-CONVENTION and type assignments, MODULE-IDENTITY, OBJECT-IDENTITY, NOTIFICATION-TYPE,
/// TRAP-TYPE; groups and compliance statements are kept for their OID only; macros are skipped. Unknown constructs are warnings.
/// </summary>
internal sealed class MibParser
{
    private static readonly HashSet<string> _macros = new(StringComparer.Ordinal)
    {
        "OBJECT-TYPE", "MODULE-IDENTITY", "OBJECT-IDENTITY", "NOTIFICATION-TYPE", "TRAP-TYPE", "OBJECT-GROUP", "NOTIFICATION-GROUP",
        "MODULE-COMPLIANCE", "AGENT-CAPABILITIES",
    };

    private readonly List<MibToken> _tokens;
    private int _pos;
    private MibModule _module = null!;

    private MibParser(List<MibToken> tokens) => _tokens = tokens;

    /// <summary>Gets the macro names that every module may import without the defining module being loaded.</summary>
    public static IReadOnlySet<string> Macros => _macros;

    /// <summary>Parses every module of a text (a file may hold several).</summary>
    public static List<MibModule> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new MibParser(MibLexer.Tokenize(text));
        var modules = new List<MibModule>();
        while (parser.Current.Kind != MibTokenKind.End)
        {
            if (parser.ParseModule(text.Length) is { } module)
            {
                modules.Add(module);
            }
            else
            {
                break;
            }
        }

        return modules;
    }

    private MibToken Current => _tokens[_pos];

    private MibToken Peek(int offset = 1) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)];

    private MibToken Next() => _tokens[_pos < _tokens.Count - 1 ? _pos++ : _pos];

    private bool Accept(string value)
    {
        if (!Current.Is(value))
        {
            return false;
        }

        _pos++;
        return true;
    }

    private MibModule? ParseModule(int size)
    {
        var name = Next();
        if (name.Kind != MibTokenKind.Word)
        {
            return null;
        }

        _module = new MibModule { Name = name.Value, Size = size };
        if (Current.Is("{"))
        {
            SkipBalanced();
        }

        if (!Accept("DEFINITIONS"))
        {
            _module.Problems.Add(new MibProblem(name.Value, name.Line, "expected DEFINITIONS after the module name", Error: true));
            return _module;
        }

        while (!Current.Is("::=") && Current.Kind != MibTokenKind.End)
        {
            _pos++;
        }

        Accept("::=");
        if (!Accept("BEGIN"))
        {
            _module.Problems.Add(new MibProblem(name.Value, Current.Line, "expected BEGIN", Error: true));
            return _module;
        }

        while (Current.Kind != MibTokenKind.End && !Current.Is("END"))
        {
            var before = _pos;
            try
            {
                ParseStatement();
            }
            catch (FormatException ex)
            {
                _module.Problems.Add(new MibProblem(_module.Name, _tokens[before].Line, ex.Message));
                Recover(before);
            }

            if (_pos == before)
            {
                _pos++;
            }
        }

        if (!Accept("END"))
        {
            _module.Problems.Add(new MibProblem(_module.Name, Current.Line, "missing END", Error: true));
        }

        return _module;
    }

    private void ParseStatement()
    {
        if (Accept("IMPORTS"))
        {
            ParseImports();
            return;
        }

        if (Accept("EXPORTS"))
        {
            SkipTo(";");
            return;
        }

        var name = Next();
        if (name.Kind != MibTokenKind.Word)
        {
            throw new FormatException($"unexpected '{name}'");
        }

        if (Current.Is("MACRO"))
        {
            SkipTo("END");
            return;
        }

        if (Current.Is("OBJECT") && Peek().Is("IDENTIFIER"))
        {
            _pos += 2;
            Expect("::=");
            Add(name, MibNodeKind.Identifier, ParseOidValue());
            return;
        }

        if (Accept("::="))
        {
            ParseTypeAssignment(name);
            return;
        }

        if (Current.Kind == MibTokenKind.Word && _macros.Contains(Current.Value))
        {
            ParseMacroValue(name, Next().Value);
            return;
        }

        throw new FormatException($"unsupported construct '{name} {Current}' (skipped)");
    }

    private void ParseImports()
    {
        var pending = new List<string>();
        while (Current.Kind != MibTokenKind.End && !Current.Is(";"))
        {
            var token = Next();
            if (token.Is("FROM"))
            {
                var module = Next().Value;
                foreach (var symbol in pending)
                {
                    _module.Imports[symbol] = module;
                }

                pending.Clear();

                // RFC 1155-style "FROM Module { oid }" module references.
                if (Current.Is("{"))
                {
                    SkipBalanced();
                }
            }
            else if (token.Kind == MibTokenKind.Word)
            {
                pending.Add(token.Value);
            }
        }

        Accept(";");
        if (pending.Count > 0)
        {
            _module.Problems.Add(new MibProblem(_module.Name, Current.Line, "imported symbols without FROM: " + string.Join(", ", pending)));
        }
    }

    private void ParseTypeAssignment(MibToken name)
    {
        string? displayHint = null;
        if (Accept("TEXTUAL-CONVENTION"))
        {
            while (!Current.Is("SYNTAX") && Current.Kind != MibTokenKind.End)
            {
                var clause = Next();
                if (clause.Is("DISPLAY-HINT") && Current.Kind == MibTokenKind.Text)
                {
                    displayHint = Next().Value;
                }
            }

            Expect("SYNTAX");
        }

        _module.Types[name.Value] = new MibTypeDefinition(name.Value, ParseType(), displayHint);
    }

    private void ParseMacroValue(MibToken name, string macro)
    {
        MibSyntax? syntax = null;
        string? access = null, units = null, description = null, augments = null, enterprise = null;
        var index = new List<string>();
        var objects = new List<string>();
        var implied = false;
        while (!Current.Is("::=") && Current.Kind != MibTokenKind.End)
        {
            var clause = Next();
            switch (clause.Value)
            {
                case "SYNTAX" when clause.Kind == MibTokenKind.Word:
                    var parsed = ParseType();
                    syntax ??= parsed;
                    break;
                case "WRITE-SYNTAX":
                    ParseType();
                    break;
                case "MAX-ACCESS" or "ACCESS":
                    access ??= Next().Value;
                    break;
                case "UNITS" when Current.Kind == MibTokenKind.Text:
                    units = Next().Value;
                    break;
                case "DESCRIPTION" when Current.Kind == MibTokenKind.Text:
                    description ??= Next().Value;
                    break;
                case "INDEX":
                    index.AddRange(WordList(out var lastImplied));
                    implied = lastImplied;
                    break;
                case "AUGMENTS":
                    augments = WordList(out _).FirstOrDefault();
                    break;
                case "OBJECTS" or "VARIABLES":
                    objects.AddRange(WordList(out _));
                    break;
                case "ENTERPRISE":
                    enterprise = Next().Value;
                    break;
                case "{":
                    _pos--;
                    SkipBalanced();
                    break;
                case "(":
                    _pos--;
                    SkipBalanced();
                    break;
                default:
                    break;
            }
        }

        Expect("::=");
        var kind = macro switch
        {
            "OBJECT-TYPE" => MibNodeKind.Object,
            "NOTIFICATION-TYPE" or "TRAP-TYPE" => MibNodeKind.Notification,
            "MODULE-IDENTITY" or "OBJECT-IDENTITY" => MibNodeKind.Identifier,
            _ => MibNodeKind.Conformance,
        };
        IReadOnlyList<OidComponent> value;
        if (macro == "TRAP-TYPE")
        {
            var number = Next();
            if (number.Kind != MibTokenKind.Number)
            {
                throw new FormatException($"TRAP-TYPE {name} needs an integer value");
            }

            value = [new OidComponent(null, long.Parse(number.Value, CultureInfo.InvariantCulture))];
        }
        else
        {
            value = ParseOidValue();
        }

        _module.Nodes.Add(new MibNode
        {
            Name = name.Value,
            Module = _module.Name,
            Kind = kind,
            Value = value,
            Line = name.Line,
            Syntax = syntax,
            Access = access,
            Units = units,
            Description = description,
            Index = index,
            ImpliedLast = implied,
            Augments = augments,
            Objects = objects,
            TrapEnterprise = enterprise,
        });
    }

    private void Add(MibToken name, MibNodeKind kind, IReadOnlyList<OidComponent> value) =>
        _module.Nodes.Add(new MibNode { Name = name.Value, Module = _module.Name, Kind = kind, Value = value, Line = name.Line });

    /// <summary>Parses <c>{ parent 1 }</c>, <c>{ iso org(3) dod(6) 1 }</c> or <c>{ 1 3 6 }</c>.</summary>
    private List<OidComponent> ParseOidValue()
    {
        Expect("{");
        var components = new List<OidComponent>();
        while (!Current.Is("}") && Current.Kind != MibTokenKind.End)
        {
            var token = Next();
            if (token.Kind == MibTokenKind.Number)
            {
                components.Add(new OidComponent(null, long.Parse(token.Value, CultureInfo.InvariantCulture)));
            }
            else if (token.Kind == MibTokenKind.Word)
            {
                long? number = null;
                if (Accept("("))
                {
                    var n = Next();
                    number = n.Kind == MibTokenKind.Number ? long.Parse(n.Value, CultureInfo.InvariantCulture) : throw new FormatException("bad OID component");
                    Expect(")");
                }

                components.Add(new OidComponent(token.Value, number));
            }
            else
            {
                throw new FormatException($"unexpected '{token}' in an OID value");
            }
        }

        Expect("}");
        if (components.Count == 0)
        {
            throw new FormatException("empty OID value");
        }

        return components;
    }

    private MibSyntax ParseType()
    {
        if (Current.Is("["))
        {
            SkipBalanced();
            if (Current.Is("IMPLICIT") || Current.Is("EXPLICIT"))
            {
                _pos++;
            }
        }

        var first = Next();
        MibSyntax syntax;
        if (first.Is("SEQUENCE") && Accept("OF"))
        {
            syntax = new MibSyntax("SEQUENCE OF", null, Next().Value);
        }
        else if (first.Is("SEQUENCE") || first.Is("CHOICE"))
        {
            SkipBalanced();
            syntax = MibSyntax.Of(first.Value);
        }
        else if (first.Is("OCTET") && Accept("STRING"))
        {
            syntax = MibSyntax.Of("OCTET STRING");
        }
        else if (first.Is("OBJECT") && Accept("IDENTIFIER"))
        {
            syntax = MibSyntax.Of("OBJECT IDENTIFIER");
        }
        else if (first.Kind == MibTokenKind.Word)
        {
            syntax = Current.Is("{") ? new MibSyntax(first.Value, NamedNumbers()) : MibSyntax.Of(first.Value);
        }
        else
        {
            throw new FormatException($"unexpected '{first}' in SYNTAX");
        }

        if (Current.Is("("))
        {
            SkipBalanced();
        }

        return syntax;
    }

    private Dictionary<long, string> NamedNumbers()
    {
        Expect("{");
        var values = new Dictionary<long, string>();
        while (!Current.Is("}") && Current.Kind != MibTokenKind.End)
        {
            var label = Next();
            if (label.Is(","))
            {
                continue;
            }

            Expect("(");
            var number = Next();
            Expect(")");
            if (number.Kind != MibTokenKind.Number)
            {
                throw new FormatException($"bad named number '{label}'");
            }

            values[long.Parse(number.Value, CultureInfo.InvariantCulture)] = label.Value;
        }

        Expect("}");
        return values;
    }

    private List<string> WordList(out bool impliedLast)
    {
        Expect("{");
        var words = new List<string>();
        impliedLast = false;
        while (!Current.Is("}") && Current.Kind != MibTokenKind.End)
        {
            var token = Next();
            if (token.Is("IMPLIED"))
            {
                impliedLast = true;
            }
            else if (token.Kind == MibTokenKind.Word)
            {
                words.Add(token.Value);
            }
        }

        Expect("}");
        return words;
    }

    private void Expect(string value)
    {
        if (!Accept(value))
        {
            throw new FormatException($"expected '{value}' but found '{Current}'");
        }
    }

    private void SkipTo(string value)
    {
        while (Current.Kind != MibTokenKind.End && !Current.Is(value))
        {
            _pos++;
        }

        Accept(value);
    }

    private void SkipBalanced()
    {
        var open = Current.Value;
        var close = open switch { "{" => "}", "(" => ")", "[" => "]", _ => null };
        if (close is null)
        {
            _pos++;
            return;
        }

        var depth = 0;
        do
        {
            var token = Next();
            if (token.Is(open))
            {
                depth++;
            }
            else if (token.Is(close))
            {
                depth--;
            }
            else if (token.Kind == MibTokenKind.End)
            {
                return;
            }
        }
        while (depth > 0);
    }

    /// <summary>After an error, skips to the next statement: a word followed by a macro, OBJECT IDENTIFIER or ::=.</summary>
    private void Recover(int from)
    {
        _pos = Math.Max(_pos, from + 1);
        while (Current.Kind != MibTokenKind.End && !Current.Is("END"))
        {
            if (Current.Kind == MibTokenKind.Word && char.IsAsciiLetterLower(Current.Value[0])
                && (_macros.Contains(Peek().Value) || (Peek().Is("OBJECT") && Peek(2).Is("IDENTIFIER"))))
            {
                return;
            }

            if (Current.Kind == MibTokenKind.Word && char.IsAsciiLetterUpper(Current.Value[0]) && Peek().Is("::="))
            {
                return;
            }

            _pos++;
        }
    }
}
