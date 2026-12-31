using System.Text.Json;
using System.Text.RegularExpressions;
using Titan.Infrastructure.Endpoints;

namespace Titan.Infrastructure.StoredText;

/// Kind is the family an alert names; Rule is the one pattern or format of it that the value breaks.
public sealed record StoredTextVerdict(string Kind, string Rule);

/// What the stored text scan looks for in each column (titan-ops architecture/background-jobs.md#background-jobs). A column
/// nobody declared is held to the input gate, so a new one is scanned under the strict rule without anyone naming it.
public static class StoredTextRules
{
    private enum ColumnRule
    {
        /// What /v1 lets a customer send.
        Gate,
        /// Text that may hold punctuation the gate refuses: only an attack's own shapes count. Those shapes are guesses, so
        /// harmless text can match one; an operator then accepts the finding.
        Prose,
        /// As Prose, for a script that runs in the customer's own VM or function: a $(...) in it is ordinary,
        /// and a word SQL also has is too, so only more of a statement counts.
        Script,
        Hash,
        PublicKey,
        TokenPrefix,
    }

    private const RegexOptions Linear = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private static readonly Dictionary<string, ColumnRule> Declared = new()
    {
        // Titan's own text: "old -> new", "source=...", "table.column row=...".
        ["admin_audit_log.detail"] = ColumnRule.Prose,
        // Written by Titan or a worker from an error, which quotes and brackets what it names.
        ["backup_observations.error"] = ColumnRule.Prose,
        ["provider_commands.last_error"] = ColumnRule.Prose,
        ["wallet_mutations.last_error"] = ColumnRule.Prose,
        ["top_ups.failure_reason"] = ColumnRule.Prose,
        ["functions.suspension_failure_reason"] = ColumnRule.Prose,
        ["functions.suspension_failure_detail"] = ColumnRule.Prose,
        // From the bank, through the payment webhook, which is outside the gate; an admin may also give the last one.
        ["payment_transactions.id"] = ColumnRule.Prose,
        ["payment_transactions.gateway"] = ColumnRule.Prose,
        ["payment_transactions.raw_content"] = ColumnRule.Prose,
        ["top_ups.payment_txn_ref"] = ColumnRule.Prose,
        // From the sign-in token.
        ["tenants.name"] = ColumnRule.Prose,
        // The URL holds {arch}.
        ["vm_templates.image_url"] = ColumnRule.Prose,
        // An answer kept as JSON text, error sentences included.
        ["idempotency_keys.response_body"] = ColumnRule.Prose,
        ["vms.user_data"] = ColumnRule.Script,
        ["function_versions.env"] = ColumnRule.Script,
        // Holds the user data of a vm.create and the environment of a function.deploy.
        ["provider_commands.payload"] = ColumnRule.Script,
        ["api_tokens.secret_hash"] = ColumnRule.Hash,
        ["console_tickets.token_hash"] = ColumnRule.Hash,
        ["functions.key_sha256"] = ColumnRule.Hash,
        ["functions.deploying_key_sha256"] = ColumnRule.Hash,
        ["function_versions.code_sha256"] = ColumnRule.Hash,
        ["idempotency_keys.request_hash"] = ColumnRule.Hash,
        ["stored_text_findings.value_sha256"] = ColumnRule.Hash,
        ["ssh_keys.public_key"] = ColumnRule.PublicKey,
        // Random base64url: about one prefix in 1,400 holds "--".
        ["api_tokens.prefix"] = ColumnRule.TokenPrefix,
    };

    // The same two columns on every resource a worker reports on.
    private static readonly HashSet<string> ProseOnEveryTable = ["request_failure_reason", "request_failure_detail"];

    private static readonly Regex SqlComment = new(@"/\*.*?\*/", Linear | RegexOptions.Singleline);

    // A quote or a bracket and a semicolon can end a query's own text; SQL after it would be the attacker's.
    private const string Breakout = @"['"")]\s*;\s*";

    private static readonly Regex SqlWord = new(
        Breakout + @"(select|insert|update|delete|drop|alter|create|truncate|exec|execute|grant|revoke|copy)\b", Linear);

    // Scripts use those words too ("$DIR"; exec x), so in a script more of the statement must follow.
    private static readonly Regex SqlStatement = new(
        Breakout
        + @"((drop|alter|create)\s+(or\s+replace\s+|temp\s+|temporary\s+|unlogged\s+|unique\s+)?"
        + @"(table|database|schema|user|role|function|procedure|view|index|extension|trigger|system|owned)\b"
        + @"|truncate\s+[\w""]|delete\s+from\b|insert\s+into\b|select\b[^;]*\bfrom\b|select\s+\w+\s*\("
        + @"|update\s+(only\s+)?[\w.""]+\s+(as\s+)?(\w+\s+)?set\b"
        + @"|(grant|revoke)\b[^;]*\b(to|from)\b|copy\b[^;]*\b(to|from)\s+(program|stdin|stdout)\b|copy\s+[\w.""]+\s+(to|from)\b"
        + @"|exec(ute)?\s+(immediate|xp_|sp_))", Linear);

    // The first one that matches names the finding.
    private static readonly (StoredTextVerdict Verdict, Regex Pattern)[] Attacks =
    [
        (new("xml", "xml-entity"), new Regex(@"<!entity\b", Linear)),
        (new("html", "html-tag"), new Regex(@"<\s*(script|iframe|object|embed|svg|img)\b", Linear)),
        (new("html", "html-script-url"), new Regex("javascript:", Linear)),
        (new("html", "html-event-handler"), new Regex(@"\bon(error|load|click|focus|mouseover)\s*=", Linear)),
        (new("sql", "sql-union-select"), new Regex(@"\bunion\s+(all\s+)?select\b", Linear)),
        (new("sql", "sql-quote-then-comment"), new Regex(@"['"")]\s*;\s*--", Linear)),
        (new("sql", "sql-always-true"), new Regex(@"'\s*or\s+'?\w+'?\s*=\s*'?\w", Linear)),
        (new("sql", "sql-sleep"), new Regex(@"\bpg_sleep\s*\(", Linear)),
    ];

    private static readonly StoredTextVerdict SqlAfterQuote = new("sql", "sql-after-quote");
    private static readonly StoredTextVerdict ShellSubstitution = new("shell", "shell-substitution");

    private static readonly Regex HashShape = new("^(sha256:)?[0-9a-f]{64}$", Linear);
    private static readonly Regex PublicKeyShape = new("^[a-z0-9@.-]+ [a-z0-9+/]+={0,2}$", Linear);
    private static readonly Regex TokenPrefixShape = new("^[a-z0-9_-]+$", Linear);

    public static IEnumerable<string> DeclaredColumns => Declared.Keys;

    /// What makes the value suspicious, or null. isJson says the column's type is JSON (or an array, read as one).
    public static StoredTextVerdict? Judge(string table, string column, string value, bool isJson = false)
    {
        ColumnRule rule = RuleOf(table, column);
        bool mayHoldJson = isJson || rule is ColumnRule.Prose or ColumnRule.Script;
        if (mayHoldJson && TryJudgeJson(rule, value, out StoredTextVerdict? verdict))
        {
            return verdict;
        }
        return JudgeText(rule, value);
    }

    /// Whether the text may stand in a log or an alert as the name of a row.
    public static bool IsPlain(string text) => JudgeText(ColumnRule.Gate, text) == null;

    private static ColumnRule RuleOf(string table, string column)
    {
        if (ProseOnEveryTable.Contains(column))
        {
            return ColumnRule.Prose;
        }
        return Declared.GetValueOrDefault($"{table}.{column}", ColumnRule.Gate);
    }

    private static StoredTextVerdict? JudgeText(ColumnRule rule, string text)
    {
        switch (rule)
        {
            case ColumnRule.Hash:
                return WrongFormatUnless(HashShape.IsMatch(text), "not-a-hash");
            case ColumnRule.PublicKey:
                return WrongFormatUnless(PublicKeyShape.IsMatch(text), "not-a-public-key");
            case ColumnRule.TokenPrefix:
                return WrongFormatUnless(TokenPrefixShape.IsMatch(text), "not-a-token-prefix");
        }

        // UNION/**/SELECT is UNION SELECT to a database.
        string withoutComments = SqlComment.Replace(text, " ");
        foreach (var (verdict, pattern) in Attacks)
        {
            if (pattern.IsMatch(text) || pattern.IsMatch(withoutComments))
            {
                return verdict;
            }
        }
        Regex sql = rule == ColumnRule.Script ? SqlStatement : SqlWord;
        if (sql.IsMatch(text) || sql.IsMatch(withoutComments))
        {
            return SqlAfterQuote;
        }
        if (rule != ColumnRule.Script && text.Contains("$(", StringComparison.Ordinal))
        {
            return ShellSubstitution;
        }
        string? gateRule = rule == ColumnRule.Gate ? InputGate.RuleBrokenBy(text) : null;
        return gateRule == null ? null : new StoredTextVerdict("refused-text", gateRule);
    }

    private static StoredTextVerdict? WrongFormatUnless(bool hasTheShape, string rule) =>
        hasTheShape ? null : new StoredTextVerdict("wrong-format", rule);

    // JSON may spell '<' as \u003C, so its strings are judged as a reader gets them. False: the text is not JSON.
    private static bool TryJudgeJson(ColumnRule rule, string text, out StoredTextVerdict? verdict)
    {
        verdict = null;
        ReadOnlySpan<char> start = text.AsSpan().TrimStart();
        if (start.IsEmpty || (start[0] != '{' && start[0] != '[' && start[0] != '"'))
        {
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 512 });
            verdict = JudgeElement(rule, document.RootElement);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static StoredTextVerdict? JudgeElement(ColumnRule rule, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return JudgeText(rule, Read(() => element.GetString()!, element.GetRawText));
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(item => JudgeElement(rule, item)).FirstOrDefault(verdict => verdict != null);
            case JsonValueKind.Object:
                return element.EnumerateObject()
                    .Select(property => JudgeText(rule, Read(() => property.Name, property.ToString)) ?? JudgeElement(rule, property.Value))
                    .FirstOrDefault(verdict => verdict != null);
            default:
                return null;
        }
    }

    // Half of a surrogate pair parses and throws when it is read: that string, or the property it names, is judged as it was
    // written.
    private static string Read(Func<string> text, Func<string> asWritten)
    {
        try
        {
            return text();
        }
        catch (InvalidOperationException)
        {
            return asWritten();
        }
    }
}
