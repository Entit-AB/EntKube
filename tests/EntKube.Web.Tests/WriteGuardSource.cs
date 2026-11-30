using System.Text;
using System.Text.RegularExpressions;
using EntKube.Web.Data;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>A handler that changes something, and the permission it must hold before it does.</summary>
public sealed record GuardedWrite(string File, string Method, TenantFeature Feature, AccessLevel Level);

/// <summary>
/// A method that looks as if it writes, but does not — with the reason, so a reviewer can check it.
/// </summary>
public sealed record NotAWrite(string File, string Method, string Reason);

/// <summary>
/// Reads a component's source to answer one question: can anything on the page reach a write
/// without first being refused?
///
/// <para>A Blazor event runs on the server whatever the page showed — a stale page, or an event
/// sent by hand, reaches the handler all the same — so the check has to be in the handler, not
/// where the button is drawn. This finds every method that calls a write on one of the
/// component's injected services (or saves through a database context), and holds each to being
/// guarded: either the method asks <c>PermissionGuard.Refuses</c> before it writes, or every
/// place that calls it is itself guarded. A call from the page's markup counts as unguarded,
/// because the markup is what a person clicks.</para>
///
/// <para>What it cannot see: a write made through something that is not injected into the
/// component (a static helper, a service handed in as a parameter). Those are found by reading,
/// and the area's tests say so.</para>
/// </summary>
internal static partial class WriteGuardSource
{
    /// <summary>
    /// The verbs a service method starts with when it changes something. A method that starts with
    /// one of these and only reads is listed as <see cref="NotAWrite"/> with the reason.
    /// </summary>
    private const string WriteVerbs =
        "Create|Add|Update|Delete|Remove|Set|Save|Sync|Apply|Install|Uninstall|Rotate|Restore|Trigger|Run|" +
        "Start|Stop|Restart|Scale|Upgrade|Provision|Deprovision|Import|Revoke|Approve|Deny|Enable|Disable|Reset|" +
        "Generate|Upload|Move|Rename|Promote|Failover|Switchover|Backup|BackUp|Purge|Cancel|Retry|Acknowledge|Ack|" +
        "Dismiss|Silence|Unsilence|Mute|Unmute|Register|Unregister|Attach|Detach|Bind|Unbind|Grant|Assign|" +
        "Unassign|Toggle|Change|Edit|Write|Put|Post|Patch|Insert|Upsert|Merge|Publish|Unpublish|Deploy|Undeploy|" +
        "Rollback|Roll|Pause|Resume|Suspend|Unsuspend|Cordon|Uncordon|Drain|Evict|Reconcile|Invite|Link|Unlink|" +
        "Adopt|Release|Claim|Mark|Clear|Flush|Kill|Exec|Execute|Send|Archive|Unarchive|Copy|Clone|Duplicate|" +
        "Seed|Initialize|Init|Configure|Ensure|Issue|Renew|Close|Reopen|Store|Persist|Replace|Expire|Extend|" +
        "Lock|Unlock|Block|Unblock|Ban|Unban|Accept|Reject|Resolve|Reorder|Test|Fix|Repair|" +
        "Recreate|Rebuild|Redeploy|Reinstall|Rerun|Resync|Regenerate|Reissue|Recover|Snapshot|Mount|Unmount|" +
        "Connect|Disconnect|Join|Leave|Transfer|Push|Pull|Rewrite|Rescan|Scan|Prune|Compact|Vacuum";

    // ───────────────────────────── Reading the files ─────────────────────────────

    internal static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);

        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "charts")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    /// <summary>
    /// A component's whole source, by its path under <c>src/EntKube.Web/Components/Pages</c> — the
    /// .razor file and, when there is one, its .razor.cs partial.
    /// </summary>
    internal static string Read(string file)
    {
        string path = Path.Combine(RepoRoot(), "src/EntKube.Web/Components/Pages", file);
        File.Exists(path).Should().BeTrue($"the area's tests name {file}, which should exist");

        string source = File.ReadAllText(path);
        string partial = path + ".cs";

        if (File.Exists(partial))
        {
            source += "\n@code {\n" + File.ReadAllText(partial) + "\n}\n";
        }

        return source;
    }

    // ───────────────────────────── Taking the source apart ─────────────────────────────

    /// <summary>One method of a component: its name, where its body starts and ends, and the body.</summary>
    internal sealed record Method(string Name, int Start, int End, string Body);

    /// <summary>
    /// The same source with every comment and the inside of every string blanked out, character for
    /// character, so that braces and names inside them neither open blocks nor look like calls.
    /// What is left lines up with the original, position for position.
    /// </summary>
    internal static string Mask(string source)
    {
        StringBuilder masked = new(source);
        int i = 0;

        while (i < source.Length)
        {
            i = MaskFrom(source, masked, i);
        }

        return masked.ToString();
    }

    // Masks one token starting at i and returns where the next one starts. Inside an interpolated
    // string, the holes ({ ... }) are code again and are left as they are.
    private static int MaskFrom(string s, StringBuilder m, int i)
    {
        char c = s[i];
        char next = i + 1 < s.Length ? s[i + 1] : '\0';

        if (c == '/' && next == '/')
        {
            int end = s.IndexOf('\n', i);
            end = end < 0 ? s.Length : end;
            Blank(m, i, end);
            return end;
        }

        if (c == '/' && next == '*')
        {
            int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
            end = end < 0 ? s.Length : end + 2;
            Blank(m, i, end);
            return end;
        }

        if (c == '@' && next == '*')
        {
            int end = s.IndexOf("*@", i + 2, StringComparison.Ordinal);
            end = end < 0 ? s.Length : end + 2;
            Blank(m, i, end);
            return end;
        }

        if (c == '"' && next == '"' && i + 2 < s.Length && s[i + 2] == '"')
        {
            int end = s.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
            end = end < 0 ? s.Length : end + 3;
            Blank(m, i + 3, Math.Max(i + 3, end - 3));
            return end;
        }

        if (c == '"' && i >= 2 && s[i - 1] == '=' && (char.IsLetterOrDigit(s[i - 2]) || s[i - 2] is '-' or ':' or '_'))
        {
            // name="..." with nothing between: a markup attribute, whose value is code (a handler,
            // a lambda) or plain text — left as it is, so a call made from it is still seen.
            int end = s.IndexOf('"', i + 1);
            int line = s.IndexOf('\n', i + 1);
            return end < 0 || (line >= 0 && line < end) ? i + 1 : end + 1;
        }

        if (c == '"' || ((c == '$' || c == '@') && (next == '"' || ((next == '$' || next == '@') && i + 2 < s.Length && s[i + 2] == '"'))))
        {
            return MaskString(s, m, i);
        }

        if (c == '\'' && Regex.IsMatch(s.AsSpan(i, Math.Min(4, s.Length - i)).ToString(), @"^'(\\.|[^\\'])'"))
        {
            int end = s.IndexOf('\'', i + (s[i + 1] == '\\' ? 3 : 2)) + 1;
            Blank(m, i + 1, end - 1);
            return end;
        }

        return i + 1;
    }

    private static int MaskString(string s, StringBuilder m, int i)
    {
        int quote = s.IndexOf('"', i);
        string prefix = s[i..quote];
        bool interpolated = prefix.Contains('$');
        bool verbatim = prefix.Contains('@');
        int j = quote + 1;

        while (j < s.Length)
        {
            char c = s[j];

            if (verbatim && c == '"' && j + 1 < s.Length && s[j + 1] == '"')
            {
                m[j] = ' ';
                m[j + 1] = ' ';
                j += 2;
                continue;
            }

            if (!verbatim && c == '\\')
            {
                m[j] = ' ';

                if (j + 1 < s.Length)
                {
                    m[j + 1] = ' ';
                }

                j += 2;
                continue;
            }

            if (c == '"')
            {
                return j + 1;
            }

            if (!verbatim && c == '\n')
            {
                // A plain string never spans lines: this quote was text in markup, not a string.
                return j;
            }

            if (interpolated && c == '{' && j + 1 < s.Length && s[j + 1] == '{')
            {
                m[j] = ' ';
                m[j + 1] = ' ';
                j += 2;
                continue;
            }

            if (interpolated && c == '{')
            {
                // A hole: code until the brace that closes it.
                int depth = 1;
                j++;

                while (j < s.Length && depth > 0)
                {
                    if (s[j] == '{')
                    {
                        depth++;
                        j++;
                    }
                    else if (s[j] == '}')
                    {
                        depth--;
                        j++;
                    }
                    else
                    {
                        j = MaskFrom(s, m, j);
                    }
                }

                continue;
            }

            m[j] = ' ';
            j++;
        }

        return j;
    }

    private static void Blank(StringBuilder m, int from, int to)
    {
        for (int k = from; k < to && k < m.Length; k++)
        {
            if (m[k] != '\n')
            {
                m[k] = ' ';
            }
        }
    }

    [GeneratedRegex(@"(?:^|[\s;{}])(?:(?:private|protected|public|internal|static|async|override|virtual|new|sealed)\s+)+(?:[\w.]+(?:<[^;{}()]*?>)?\??(?:\[\])?\s+)(\w+)\s*(?:<[^;{}()]*?>)?\s*\(", RegexOptions.Multiline)]
    private static partial Regex MethodStart();

    /// <summary>Every method the component declares, with block bodies and expression bodies alike.</summary>
    internal static IReadOnlyList<Method> Methods(string source)
    {
        string masked = Mask(source);
        List<Method> methods = [];

        foreach (Match match in MethodStart().Matches(masked))
        {
            string name = match.Groups[1].Value;
            int open = masked.IndexOf('(', match.Groups[1].Index + name.Length - 1);
            int close = MatchingClose(masked, open, '(', ')');

            if (close < 0)
            {
                continue;
            }

            int k = close + 1;

            while (k < masked.Length && char.IsWhiteSpace(masked[k]))
            {
                k++;
            }

            if (masked.AsSpan(k).StartsWith("where"))
            {
                k = masked.IndexOf('{', k);
            }

            if (k < masked.Length && masked[k] == '{')
            {
                int end = MatchingClose(masked, k, '{', '}');

                if (end > 0)
                {
                    methods.Add(new Method(name, k, end + 1, masked[k..(end + 1)]));
                }
            }
            else if (k + 1 < masked.Length && masked[k] == '=' && masked[k + 1] == '>')
            {
                int end = EndOfExpression(masked, k + 2);
                methods.Add(new Method(name, k, end, masked[k..end]));
            }
        }

        return methods;
    }

    private static int MatchingClose(string s, int open, char opener, char closer)
    {
        int depth = 0;

        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == opener)
            {
                depth++;
            }
            else if (s[i] == closer)
            {
                depth--;

                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    // An expression body runs to the semicolon that is not inside brackets of any kind.
    private static int EndOfExpression(string s, int from)
    {
        int depth = 0;

        for (int i = from; i < s.Length; i++)
        {
            char c = s[i];

            if (c is '(' or '{' or '[')
            {
                depth++;
            }
            else if (c is ')' or '}' or ']')
            {
                depth--;
            }
            else if (c == ';' && depth == 0)
            {
                return i + 1;
            }
        }

        return s.Length;
    }

    [GeneratedRegex(@"^@inject\s+.+\s+(\w+)\s*$", RegexOptions.Multiline)]
    private static partial Regex RazorInject();

    [GeneratedRegex(@"\[Inject\][^;{]*?\s(\w+)\s*\{\s*get;", RegexOptions.Singleline)]
    private static partial Regex AttributeInject();

    // A service handed in by the page that renders the component, rather than injected — AlertPanel
    // is given its PrometheusService this way. Its writes are the component's writes all the same.
    [GeneratedRegex(@"\[(?:Parameter|CascadingParameter)\][^;{]*?\s(?:I[A-Z]\w*|\w+(?:Service|Api|Client|Runner|Orchestrator|Factory))\??\s+(\w+)\s*\{\s*get;", RegexOptions.Singleline)]
    private static partial Regex ServiceParameter();

    /// <summary>The names the component's services go by: injected, or handed in as a parameter.</summary>
    internal static IReadOnlySet<string> InjectedNames(string source)
    {
        HashSet<string> names = [];

        foreach (Match m in ServiceParameter().Matches(source))
        {
            names.Add(m.Groups[1].Value);
        }

        foreach (Match m in RazorInject().Matches(source))
        {
            names.Add(m.Groups[1].Value);
        }

        foreach (Match m in AttributeInject().Matches(source))
        {
            names.Add(m.Groups[1].Value);
        }

        return names;
    }

    /// <summary>
    /// The writes a piece of code makes directly: a write verb called on an injected service, or a
    /// database context saving or bulk-changing rows. Opening a database context
    /// (<c>CreateDbContextAsync</c>) starts with "Create" but writes nothing; what is done with the
    /// context afterwards is what counts.
    /// </summary>
    internal static IReadOnlyList<string> WritesIn(string maskedCode, IReadOnlySet<string> injected)
    {
        List<string> writes = [];

        if (injected.Count > 0)
        {
            string services = string.Join('|', injected.Select(Regex.Escape));
            Regex call = new($@"\b({services})\s*\??\.\s*((?!CreateDbContext)(?:{WriteVerbs})\w*)\s*[<(]");

            foreach (Match m in call.Matches(maskedCode))
            {
                writes.Add($"{m.Groups[1].Value}.{m.Groups[2].Value}");
            }
        }

        foreach (Match m in Regex.Matches(maskedCode, @"\.\s*(SaveChanges(?:Async)?|ExecuteDeleteAsync|ExecuteUpdateAsync|ExecuteDelete|ExecuteUpdate)\s*\("))
        {
            writes.Add(m.Groups[1].Value);
        }

        return writes;
    }

    [GeneratedRegex(@"PermissionGuard\s*\.\s*Refuses(?:Async)?\s*\([^;]*?TenantFeature\.(\w+)\s*,\s*AccessLevel\.(\w+)", RegexOptions.Singleline)]
    private static partial Regex Guard();

    /// <summary>
    /// The permissions a method asks for before its first write (or anywhere, when it writes
    /// nothing itself). A guard after the write is no guard.
    /// </summary>
    internal static IReadOnlyList<(TenantFeature Feature, AccessLevel Level)> GuardsBeforeFirstWrite(Method method, IReadOnlySet<string> injected, IReadOnlySet<string> writingMethods)
    {
        int firstWrite = FirstWritePosition(method, injected, writingMethods);
        List<(TenantFeature, AccessLevel)> guards = [];

        foreach (Match m in Guard().Matches(method.Body))
        {
            if (m.Index > firstWrite)
            {
                break;
            }

            if (Enum.TryParse(m.Groups[1].Value, out TenantFeature feature) && Enum.TryParse(m.Groups[2].Value, out AccessLevel level))
            {
                guards.Add((feature, level));
            }
        }

        return guards;
    }

    // Where in the method the first write happens: its own call to a service, or a call to another
    // method of the component that writes.
    private static int FirstWritePosition(Method method, IReadOnlySet<string> injected, IReadOnlySet<string> writingMethods)
    {
        int first = method.Body.Length;
        string body = method.Body;

        if (injected.Count > 0)
        {
            string services = string.Join('|', injected.Select(Regex.Escape));
            Match direct = Regex.Match(body, $@"\b({services})\s*\??\.\s*(?!CreateDbContext)(?:{WriteVerbs})\w*\s*[<(]");

            if (direct.Success)
            {
                first = Math.Min(first, direct.Index);
            }
        }

        Match save = Regex.Match(body, @"\.\s*(?:SaveChanges(?:Async)?|ExecuteDeleteAsync|ExecuteUpdateAsync)\s*\(");

        if (save.Success)
        {
            first = Math.Min(first, save.Index);
        }

        foreach (string other in writingMethods.Where(w => w != method.Name))
        {
            Match call = Regex.Match(body, $@"\b{Regex.Escape(other)}\b");

            if (call.Success)
            {
                first = Math.Min(first, call.Index);
            }
        }

        return first;
    }

    // ───────────────────────────── The questions the area tests ask ─────────────────────────────

    /// <summary>
    /// Every method of the component that writes, directly or through another method of the
    /// component, and is not itself listed as not writing.
    /// </summary>
    internal static IReadOnlySet<string> WritingMethods(string source, IReadOnlySet<string> notWrites)
    {
        IReadOnlyList<Method> methods = Methods(source);
        IReadOnlySet<string> injected = InjectedNames(source);
        HashSet<string> writing = [.. methods.Where(m => !notWrites.Contains(m.Name) && WritesIn(m.Body, injected).Count > 0).Select(m => m.Name)];

        // A method that calls a writing method writes too — but only through that method, which is
        // where its guard is looked for. This closes over helpers that call helpers.
        bool grew = true;

        while (grew)
        {
            grew = false;

            foreach (Method m in methods)
            {
                if (writing.Contains(m.Name) || notWrites.Contains(m.Name))
                {
                    continue;
                }

                if (writing.Any(w => Regex.IsMatch(m.Body, $@"\b{Regex.Escape(w)}\b")))
                {
                    writing.Add(m.Name);
                    grew = true;
                }
            }
        }

        return writing;
    }

    /// <summary>
    /// The writes in a component that something can reach without being refused first, each with
    /// what reaches it. Empty when every write is guarded.
    /// </summary>
    internal static IReadOnlyList<string> UnguardedWrites(string file, IReadOnlySet<string> notWrites) =>
        UnguardedWritesIn(file, Read(file), notWrites);

    /// <summary>The same question, asked of source text — so the reading itself can be tested.</summary>
    internal static IReadOnlyList<string> UnguardedWritesIn(string file, string source, IReadOnlySet<string> notWrites)
    {
        string masked = Mask(source);
        IReadOnlyList<Method> methods = Methods(source);
        IReadOnlySet<string> injected = InjectedNames(source);
        IReadOnlySet<string> writing = WritingMethods(source, notWrites);
        HashSet<string> guarded = [.. methods.Where(m => writing.Contains(m.Name) && GuardsBeforeFirstWrite(m, injected, writing).Count > 0).Select(m => m.Name)];
        List<string> problems = [];

        // A method is safe when it is guarded, or when everything that calls it is. Settle that
        // from the guarded methods outward until nothing changes.
        HashSet<string> safe = [.. guarded];
        bool grew = true;

        while (grew)
        {
            grew = false;

            foreach (string name in writing.Where(w => !safe.Contains(w)))
            {
                IReadOnlyList<string> callers = CallersOf(name, masked, source, methods);

                if (callers.Count > 0 && callers.All(safe.Contains))
                {
                    safe.Add(name);
                    grew = true;
                }
            }
        }

        foreach (string name in writing.Where(w => !safe.Contains(w)).Order(StringComparer.Ordinal))
        {
            IReadOnlyList<string> callers = CallersOf(name, masked, source, methods);
            string from = callers.Count == 0 ? "nothing that can be found calls it" : $"reached from {string.Join(", ", callers.Distinct())}";
            problems.Add($"{file}: {name} writes without a guard ({from})");
        }

        // A write made outside any method — straight from the markup, or from a lambda in a field —
        // cannot be guarded at all: it has to become a method that asks first.
        string outside = OutsideMethods(masked, methods);

        foreach (string write in WritesIn(outside, injected))
        {
            problems.Add($"{file}: {write} is called outside any method (from the markup or a field); move it into a guarded method");
        }

        return problems;
    }

    /// <summary>
    /// The methods of the component that call <paramref name="name"/>, with "markup" for a call
    /// from the page itself. The declaration and <c>nameof</c> do not count.
    /// </summary>
    internal static IReadOnlyList<string> CallersOf(string name, string masked, string source, IReadOnlyList<Method> methods)
    {
        List<string> callers = [];
        Regex use = new($@"(?<![\w.]){Regex.Escape(name)}\b(?!\s*=[^=>])");

        // Looked for in the masked source, where a name mentioned in a comment or a string is not a
        // call, but a markup attribute still is — and attributed to the method holding it, if any.
        foreach (Match m in use.Matches(masked))
        {
            if (IsDeclaration(source, m.Index, name) || IsNameOf(source, m.Index))
            {
                continue;
            }

            Method? holder = methods.Where(x => x.Start <= m.Index && m.Index < x.End).OrderBy(x => x.End - x.Start).FirstOrDefault();

            if (holder?.Name == name)
            {
                continue;
            }

            callers.Add(holder?.Name ?? "markup");
        }

        return callers;
    }

    private static bool IsDeclaration(string source, int index, string name)
    {
        int lineStart = source.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        string before = source[lineStart..index];

        return Regex.IsMatch(before, @"(?:private|protected|public|internal|static|async|override|virtual)\s[^=();]*$")
            && source.AsSpan(index + name.Length).TrimStart().StartsWith("(");
    }

    private static bool IsNameOf(string source, int index) =>
        index >= 7 && source.AsSpan(Math.Max(0, index - 8), Math.Min(8, index)).ToString().Contains("nameof(");

    // The source as written, with every method body blanked: what is left is the markup, the
    // fields and the declarations.
    private static string OutsideMethods(string source, IReadOnlyList<Method> methods)
    {
        StringBuilder outside = new(source);

        foreach (Method method in methods)
        {
            for (int k = method.Start; k < method.End; k++)
            {
                if (outside[k] != '\n')
                {
                    outside[k] = ' ';
                }
            }
        }

        return outside.ToString();
    }

    // ───────────────────────────── Assertions ─────────────────────────────

    /// <summary>
    /// Each listed write asks for exactly the permission and level the area decided, before it
    /// writes — and the component takes the permissions the page hands down.
    /// </summary>
    internal static void AssertGuarded(IEnumerable<GuardedWrite> writes)
    {
        List<string> problems = [];

        foreach (IGrouping<string, GuardedWrite> byFile in writes.GroupBy(w => w.File))
        {
            string source = Read(byFile.Key);
            IReadOnlyList<Method> methods = Methods(source);
            IReadOnlySet<string> injected = InjectedNames(source);
            IReadOnlySet<string> writing = WritingMethods(source, new HashSet<string>());

            if (!Regex.IsMatch(source, @"\[CascadingParameter\][^;{]*EffectivePermissions\?\s+Permissions\s*\{"))
            {
                problems.Add($"{byFile.Key}: does not take the page's permissions ([CascadingParameter] public EffectivePermissions? Permissions)");
            }

            foreach (GuardedWrite write in byFile)
            {
                List<Method> named = [.. methods.Where(m => m.Name == write.Method)];

                if (named.Count == 0)
                {
                    problems.Add($"{write.File}: has no method {write.Method}");
                    continue;
                }

                foreach (Method m in named)
                {
                    IReadOnlyList<(TenantFeature Feature, AccessLevel Level)> guards = GuardsBeforeFirstWrite(m, injected, writing);

                    if (!guards.Contains((write.Feature, write.Level)))
                    {
                        string found = guards.Count == 0 ? "no guard" : string.Join(", ", guards.Select(g => $"{g.Feature}: {g.Level}"));
                        problems.Add($"{write.File}: {write.Method} should ask {write.Feature}: {write.Level} before it writes; it asks {found}");
                    }
                }
            }
        }

        problems.Should().BeEmpty();
    }

    /// <summary>
    /// Nothing in the area's components reaches a write without a guard; every guarded write is in
    /// the area's table, so its level was decided rather than left to whoever wrote the guard; and
    /// every exemption still names a method that exists.
    /// </summary>
    internal static void AssertComplete(IEnumerable<string> files, IEnumerable<GuardedWrite> writes, IEnumerable<NotAWrite> notWrites)
    {
        List<string> problems = [];
        List<NotAWrite> exempt = [.. notWrites];
        List<GuardedWrite> listed = [.. writes];

        foreach (string file in files)
        {
            string source = Read(file);
            HashSet<string> notHere = [.. exempt.Where(n => n.File == file).Select(n => n.Method)];
            problems.AddRange(UnguardedWritesIn(file, source, notHere));

            IReadOnlyList<Method> methods = Methods(source);
            IReadOnlySet<string> injected = InjectedNames(source);
            IReadOnlySet<string> writing = WritingMethods(source, notHere);

            foreach (Method m in methods.Where(m => writing.Contains(m.Name) && GuardsBeforeFirstWrite(m, injected, writing).Count > 0))
            {
                if (!listed.Any(w => w.File == file && w.Method == m.Name))
                {
                    problems.Add($"{file}: {m.Name} is guarded but not in the area's table of writes");
                }
            }
        }

        foreach (GuardedWrite w in listed.Where(w => !files.Contains(w.File)))
        {
            problems.Add($"{w.File}: is in the table of writes but not in the area's list of components");
        }

        foreach (NotAWrite n in exempt)
        {
            string source = Read(n.File);

            if (!Methods(source).Any(m => m.Name == n.Method))
            {
                problems.Add($"{n.File}: the exemption for {n.Method} names a method that no longer exists");
            }
            else if (WritingMethods(source, new HashSet<string>()).Contains(n.Method) is false)
            {
                problems.Add($"{n.File}: {n.Method} is exempted but nothing in it looks like a write; drop the exemption");
            }
        }

        problems.Should().BeEmpty();
    }
}
