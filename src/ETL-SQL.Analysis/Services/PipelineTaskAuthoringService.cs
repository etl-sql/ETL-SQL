using System.Text;
using System.Text.RegularExpressions;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using CoreParser = ETL_SQL.Core.Parser.Parser;

namespace ETL_SQL.Analysis.Services;

/// <summary>
/// One editable task on the pipeline canvas: a top-level section label immediately followed by the
/// <c>EXECUTE &lt;connection&gt; BEGIN … END</c> block it introduces.
///
/// <para><c>Id</c> is the label name, and it is the whole reason a task is addressable at all. Node
/// ids in the read-only projection are positional (<c>s0</c>, <c>s1</c>, …), so inserting a statement
/// by hand renumbers every node after it and the canvas would lose track of which box the author was
/// editing. A label is written into the script, survives a hand edit, and is what the author sees.</para>
/// </summary>
public sealed record PipelineTask(
    string Id,
    PipelineTaskKind Kind,
    string Connection,
    string Body,
    int Line,
    int StartOffset,
    int EndOffset,
    IReadOnlyList<PipelineDependency> DependsOn,
    bool Guarded = false,
    string? Gate = null,
    int StatementStart = -1,
    int InnerStart = -1,
    int InnerEnd = -1,
    string? Container = null,
    string? Variable = null,
    string? Collection = null,
    int EndLine = 0,
    bool HasElse = false,
    IReadOnlyDictionary<string, string>? Fields = null);

/// <summary>
/// When a task runs relative to the one it waits for.
///
/// <para>Every condition other than <see cref="Always"/> costs the script something visible: the
/// task it waits for is wrapped in a <c>BEGIN TRY</c> / <c>BEGIN CATCH</c> guard that records its
/// outcome, and the dependent is wrapped in the <c>IF</c> that reads it. Both are written into the
/// file, so the run-time behaviour is the script's, not the canvas's.</para>
/// </summary>
public enum PipelineEdgeCondition
{
    /// <summary>Plain precedence. A failure upstream still aborts the run, as it always has.</summary>
    Always,

    /// <summary>Runs only when the task it waits for finished without throwing.</summary>
    OnSuccess,

    /// <summary>Runs only when the task it waits for threw.</summary>
    OnFailure,

    /// <summary>
    /// Runs either way. The upstream failure is caught and no longer aborts the run, which is the
    /// whole point of the edge and the reason it is not the default.
    /// </summary>
    OnCompletion,

    /// <summary>Runs when the author's own expression is true.</summary>
    Expression,
}

/// <summary>
/// One declared prerequisite, and the condition under which it hands over.
/// </summary>
/// <param name="Expression">The author's condition, for <see cref="PipelineEdgeCondition.Expression"/>.</param>
public sealed record PipelineDependency(
    string Id,
    PipelineEdgeCondition Condition = PipelineEdgeCondition.Always,
    string? Expression = null);

/// <summary>
/// What a task does, and therefore which statement the canvas writes for it.
///
/// <para>Every kind is one top-level statement under one label. That is the constraint that keeps a
/// task addressable and a delete exact; a kind that needed several statements would need a different
/// identity model, so it does not belong here.</para>
/// </summary>
public enum PipelineTaskKind
{
    /// <summary><c>EXECUTE &lt;connection&gt; BEGIN … END</c> — SQL pushed to a connection.</summary>
    Execution,

    /// <summary><c>COPY FILE &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    CopyFile,

    /// <summary><c>MOVE FILE &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    MoveFile,

    /// <summary><c>RENAME FILE &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    RenameFile,

    /// <summary><c>DELETE FILE &lt;source&gt;</c>.</summary>
    DeleteFile,

    /// <summary><c>CREATE DIRECTORY &lt;source&gt;</c>.</summary>
    CreateDirectory,

    /// <summary><c>DELETE DIRECTORY &lt;source&gt;</c>.</summary>
    DeleteDirectory,

    /// <summary>
    /// <c>DELETE DIRECTORY CONTENTS &lt;source&gt;</c> — empties a directory and keeps it.
    /// </summary>
    DeleteDirectoryContents,

    /// <summary><c>RENAME DIRECTORY &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    RenameDirectory,

    /// <summary><c>MOVE DIRECTORY &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    MoveDirectory,

    /// <summary><c>COPY DIRECTORY &lt;source&gt; TO &lt;target&gt;</c>.</summary>
    CopyDirectory,

    /// <summary><c>ASSERT &lt;condition&gt;, &lt;message&gt;</c> — a quality gate that halts the run.</summary>
    Validation,

    /// <summary><c>SEND EMAIL TO … SUBJECT … BODY … AT &lt;connection&gt;</c>.</summary>
    Notification,

    /// <summary>
    /// <c>PARALLEL BEGIN … END</c> — a container whose children run at the same time.
    ///
    /// <para>This is the only construct in ETL-SQL that means concurrency, and the only way the
    /// canvas can express it. Nothing about layout, and no number of incoming edges, ever implies
    /// it: concurrency is something the author asks for and the script says.</para>
    /// </summary>
    Parallel,

    /// <summary><c>FOREACH @item IN &lt;collection&gt; BEGIN … END</c> — a container run per item.</summary>
    Foreach,

    /// <summary>
    /// A transaction scope: <c>BEGIN TRY BEGIN TRANSACTION; … COMMIT; END TRY BEGIN CATCH … END
    /// CATCH</c>.
    ///
    /// <para>ETL-SQL has no single transaction statement — <c>BEGIN TRANSACTION</c> and
    /// <c>COMMIT</c> are separate — so a scope that was only those two would be two statements under
    /// one label and would have no identity to edit against. Wrapping them in the documented
    /// rollback handler makes the scope one statement and gives it the behaviour an author expects
    /// from the word: a failure inside rolls the whole thing back.</para>
    /// </summary>
    Transaction,

    /// <summary>
    /// <c>IF &lt;condition&gt; BEGIN … END [ELSE BEGIN … END]</c> — a container whose children run
    /// only when the condition holds, and optionally a second branch that runs when it does not.
    ///
    /// <para>The IF body is addressed by the label and the ELSE body by
    /// <see cref="PipelineTaskAuthoringService.ElseScope"/>, so each branch has its own identity. An
    /// <c>ELSE IF</c> chain is left to the script: its statements stay read-only projection stages.</para>
    /// </summary>
    If,

    /// <summary><c>FOR @i = &lt;start&gt; TO &lt;end&gt; [STEP n] BEGIN … END</c> — a counted loop.</summary>
    For,

    /// <summary><c>WHILE &lt;condition&gt; BEGIN … END</c> — a container run until the test fails.</summary>
    While,

    /// <summary><c>THROW &lt;message&gt;</c> — fails the run deliberately.</summary>
    Throw,

    /// <summary><c>BREAK</c> — leaves the innermost loop. Only legal inside one.</summary>
    Break,

    /// <summary><c>CONTINUE</c> — starts the loop's next item. Only legal inside one.</summary>
    Continue,

    /// <summary><c>WAITFOR DELAY 'hh:mm:ss'</c> or <c>WAITFOR TIME 'hh:mm:ss'</c>.</summary>
    WaitFor,

    /// <summary>
    /// <c>SELECT … INTO #temp FROM connection.table [WHERE …]</c> — reads rows from a connection into a
    /// <c>#temp</c> table the rest of the run can use. ETL-SQL's own statement, run by the engine.
    /// </summary>
    Extract,

    /// <summary><c>INSERT INTO connection.table (…) SELECT … FROM #temp</c> — appends staged rows.</summary>
    Load,

    /// <summary>
    /// <c>MERGE INTO connection.table … USING #temp … ON keys</c> — updates the rows that exist and
    /// inserts the ones that do not.
    /// </summary>
    Upsert,

    /// <summary>
    /// <c>SELECT cols[, expr AS name] INTO #next FROM #prev [WHERE …]</c> — keeps some columns, adds
    /// calculated ones, and filters rows, from one <c>#temp</c> into another.
    /// </summary>
    Reshape,

    /// <summary>
    /// <c>SELECT l.*, r.cols INTO #next FROM #left AS l INNER|LEFT JOIN #right AS r ON …</c> — brings
    /// chosen columns across from a second <c>#temp</c>, matched on same-named keys.
    /// </summary>
    Join,

    /// <summary><c>SELECT groups, measures INTO #next FROM #prev GROUP BY groups</c>.</summary>
    Summarise,

    /// <summary>
    /// <c>EXPECT SCHEMA #temp (column TYPE [NOT NULL], …) [ON DRIFT WARN]</c> — fails the run, or
    /// warns, when a staged table is missing a column or has the wrong type.
    /// </summary>
    ExpectSchema,

    /// <summary><c>DROP TABLE #temp</c> — frees a staged table once nothing later needs it.</summary>
    DropTemp,
}

/// <summary>How a kind behaves, for the handful of places that have to ask.</summary>
public static class PipelineTaskKinds
{
    /// <summary>Kinds that hold other tasks.</summary>
    public static bool IsContainer(this PipelineTaskKind kind) =>
        kind is PipelineTaskKind.Parallel
            or PipelineTaskKind.Foreach
            or PipelineTaskKind.Transaction
            or PipelineTaskKind.If
            or PipelineTaskKind.For
            or PipelineTaskKind.While;

    /// <summary>
    /// Containers that run their children once per item.
    ///
    /// <para>This is what <c>BREAK</c> and <c>CONTINUE</c> need: the engine refuses them anywhere
    /// else, so the canvas has to know which containers are loops before it offers them.</para>
    /// </summary>
    public static bool IsLoop(this PipelineTaskKind kind) =>
        kind is PipelineTaskKind.Foreach or PipelineTaskKind.For or PipelineTaskKind.While;

    /// <summary>Kinds that are only legal inside a loop.</summary>
    public static bool NeedsALoop(this PipelineTaskKind kind) =>
        kind is PipelineTaskKind.Break or PipelineTaskKind.Continue;

    /// <summary>Kinds whose statement names a second path as well as a first.</summary>
    public static bool HasTarget(this PipelineTaskKind kind) =>
        kind is PipelineTaskKind.CopyFile
            or PipelineTaskKind.MoveFile
            or PipelineTaskKind.RenameFile
            or PipelineTaskKind.RenameDirectory
            or PipelineTaskKind.MoveDirectory
            or PipelineTaskKind.CopyDirectory;

    /// <summary>
    /// The kind a client named, or null when it named one that does not exist.
    ///
    /// <para>Shared by every host rather than reimplemented per route: the desktop and the Portal
    /// serve the same Studio build, so a kind one of them understands and the other silently
    /// rewrites is a defect the author only sees at run time. A name this build does not know is a
    /// refusal the canvas reports; guessing at some default kind would write a statement nobody
    /// asked for.</para>
    ///
    /// <para>Naming nothing is different from naming something wrong, and stays what it has always
    /// been: <see cref="PipelineTaskKind.Execution"/>, the same default
    /// <see cref="PipelineTaskDraft"/> carries. Nothing is written on that alone — an execution
    /// draft with no connection and no body is refused for those.</para>
    /// </summary>
    public static PipelineTaskKind? Parse(string? kind)
    {
        var name = (kind ?? string.Empty).Trim();
        if (name.Length == 0) return PipelineTaskKind.Execution;
        if (RetiredNames.TryGetValue(name, out var retired)) return retired;
        return Enum.TryParse<PipelineTaskKind>(name, ignoreCase: true, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Kind names an older client still sends.
    ///
    /// <para><c>fileoperation</c> meant COPY FILE back when copying was the only file verb the
    /// canvas could write. A client pinned to that build is still out there, and refusing the name
    /// would break a palette chip that used to work.</para>
    /// </summary>
    private static readonly Dictionary<string, PipelineTaskKind> RetiredNames =
        new(StringComparer.OrdinalIgnoreCase) { ["fileoperation"] = PipelineTaskKind.CopyFile };

    /// <summary>Kinds whose statement names a path on the file system.</summary>
    public static bool HasSource(this PipelineTaskKind kind) =>
        kind.HasTarget()
        || kind is PipelineTaskKind.DeleteFile
            or PipelineTaskKind.CreateDirectory
            or PipelineTaskKind.DeleteDirectory
            or PipelineTaskKind.DeleteDirectoryContents;
}

/// <summary>
/// A task to add. Which fields matter depends on <c>Kind</c>; the rest are ignored rather than
/// validated, so a caller can carry one draft across a kind change without losing what it typed.
/// </summary>
/// <param name="After">Id of the task it follows, or null to append at the end of the script.</param>
/// <param name="Into">
/// Id of the container it goes inside, for a drop onto a container rather than beside a task.
///
/// <para>Separate from <c>After</c> because an empty container has no child to sit after, and
/// because an add followed by a nest would be two edits — two entries in the author's undo history
/// for one gesture, with a moment in between where the statement is in the wrong block.</para>
/// </param>
/// <param name="Variable">Foreach and For: the loop variable, with or without its leading <c>@</c>.</param>
/// <param name="Collection">Foreach only: what it iterates — a list variable, a <c>#temp</c>, or a subquery.</param>
/// <param name="Start">For only: the first value of the counter.</param>
/// <param name="End">For only: the last value of the counter.</param>
/// <param name="Step">For only: how far the counter moves each time, or null for one.</param>
/// <param name="Delay">WaitFor only: <c>hh:mm:ss</c>, read as a duration or a wall-clock time.</param>
/// <param name="Until">
/// WaitFor only: true to wait until that time of day rather than for that long. Two forms of one
/// statement rather than two kinds, because <c>WAITFOR</c> is one thing an author is looking for.
/// </param>
public sealed record PipelineTaskDraft(
    string Id,
    PipelineTaskKind Kind = PipelineTaskKind.Execution,
    string? Connection = null,
    string? Body = null,
    string? Source = null,
    string? Target = null,
    string? Condition = null,
    string? Message = null,
    string? Recipient = null,
    string? Sender = null,
    string? Subject = null,
    string? After = null,
    string? Variable = null,
    string? Collection = null,
    string? Start = null,
    string? End = null,
    string? Step = null,
    string? Delay = null,
    bool Until = false,
    string? Into = null,
    string? Table = null,
    string? Columns = null,
    string? Keys = null,
    string? Right = null,
    string? JoinType = null,
    string? Measures = null,
    string? Derived = null,
    string? Schema = null,
    bool WarnOnly = false);

/// <summary>
/// The field edits a host received, by the names <see cref="PipelineTask.Fields"/> reports.
///
/// <para>Shared by every host so that none of them can forget a field: a host that passed four of
/// these through and dropped the fifth would apply an edit the author only partly made.</para>
/// </summary>
public static class PipelineTaskFieldEdits
{
    public static IReadOnlyDictionary<string, string?> From(
        string? source, string? target, string? condition, string? message, string? recipient,
        string? sender, string? subject, string? start, string? end, string? step, string? delay) =>
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["source"] = source,
            ["target"] = target,
            ["condition"] = condition,
            ["message"] = message,
            ["recipient"] = recipient,
            ["sender"] = sender,
            ["subject"] = subject,
            ["start"] = start,
            ["end"] = end,
            ["step"] = step,
            ["delay"] = delay,
        };
}

/// <summary>
/// The outcome of an edit. A refusal carries the reason rather than handing back the original script
/// as if nothing had been asked: a canvas that silently keeps its old bytes looks exactly like a
/// canvas that applied the edit, which is the failure shape this surface must not have.
/// </summary>
public sealed record PipelineEditResult(bool Applied, string Script, string? Error = null)
{
    public static PipelineEditResult Ok(string script) => new(true, script);
    public static PipelineEditResult Refused(string script, string error) => new(false, script, error);
}

/// <summary>
/// Reads and edits pipeline tasks in `.etlsql` text without disturbing anything else in the file.
///
/// <para>Every edit is a span replacement computed from the canonical parse: an insertion, a
/// relocation, or a replacement of one token run. Bytes outside the affected span — including line
/// endings, comments, indentation, and every statement the canvas does not model — come through
/// unchanged, and the result is reparsed before it is returned. An edit that would produce a script
/// the parser rejects is refused with its reason, never applied and never silently dropped.</para>
///
/// <para>Deliberately narrow: only a top-level label followed directly by a statement this service
/// models is a task. A label inside a block is scoped to that block, and a statement with no label
/// has no stable identity to edit against, so both are left alone and are visible on the canvas as
/// ordinary read-only projection stages.</para>
///
/// <para>A conditional precedence edge is the one thing that puts a wrapper around a task's
/// statement: a <c>BEGIN TRY</c> guard on the task being watched, recording its outcome in
/// <c>@&lt;label&gt;_status</c>, and an <c>IF</c> gate on the task that waits, reading it. Both are
/// derived from the <c>-- @after:</c> declaration rather than tracked beside it, so a hand-edited
/// tag produces the control flow it describes and a removed edge takes its wrapper with it. Only a
/// wrapper carrying that bookkeeping is treated as this service's; anything else is the author's
/// control flow and is never rewritten.</para>
/// </summary>
public sealed partial class PipelineTaskAuthoringService
{
    /// <summary>Labels the canvas writes: an identifier the lexer reads back as one token.</summary>
    public static bool IsValidTaskId(string? id) =>
        !string.IsNullOrEmpty(id)
        && (char.IsLetter(id[0]) || id[0] == '_')
        && id.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>What names an IF's ELSE branch: the IF's label with this suffix.</summary>
    public const string ElseSuffix = ":else";

    /// <summary>
    /// The name of an IF's ELSE branch, used wherever a container is named — as <c>Into</c>, as a
    /// nesting target, and as the <c>Container</c> of the tasks inside it.
    ///
    /// <para>A task label cannot contain a colon, so this can never collide with a task, and it gives
    /// the second body under one label the identity a drop needs to say which branch it landed in.
    /// It names a branch, never a task: removing or renaming by this name finds nothing.</para>
    /// </summary>
    public static string ElseScope(string ifId) => ifId + ElseSuffix;

    /// <summary>The task that owns a container name, and whether the name is its ELSE branch.</summary>
    private static (string Owner, bool Else) SplitScope(string scope) =>
        scope.EndsWith(ElseSuffix, StringComparison.OrdinalIgnoreCase)
            ? (scope[..^ElseSuffix.Length], true)
            : (scope, false);

    /// <summary>The task a container name belongs to — the IF itself for its ELSE branch.</summary>
    private static PipelineTask? FindContainer(IReadOnlyList<PipelineTask> tasks, string? scope) =>
        scope is null ? null : Find(tasks, SplitScope(scope).Owner);

    /// <summary>
    /// Resolves a container name to the task that holds it and which of its bodies is meant, or the
    /// reason it cannot hold anything.
    /// </summary>
    private static (PipelineTask? Container, bool Else, string? Error) ResolveContainer(IReadOnlyList<PipelineTask> tasks, string scope)
    {
        var (owner, isElse) = SplitScope(scope);
        var container = Find(tasks, owner);
        if (container is null) return (null, false, $"No task called '{owner}'.");
        if (!container.Kind.IsContainer()) return (null, false, $"'{container.Id}' does not hold other tasks.");
        if (isElse && container.Kind != PipelineTaskKind.If)
            return (null, false, $"'{container.Id}' is not an IF, so it has no ELSE.");
        if (isElse && !container.HasElse)
            return (null, false, $"'{container.Id}' has no ELSE yet. Add one to it first.");
        return (container, isElse, null);
    }

    /// <summary>The tasks a script declares, in script order.</summary>
    public IReadOnlyList<PipelineTask> Read(string? script)
    {
        if (string.IsNullOrWhiteSpace(script)) return [];
        if (!TryParse(script, out var ast, out _)) return [];
        return ReadTasks(script, ast);
    }

    /// <summary>Adds a task after <c>draft.After</c>, or at the end of the script.</summary>
    public PipelineEditResult Add(string? script, PipelineTaskDraft draft)
    {
        var source = script ?? string.Empty;
        ArgumentNullException.ThrowIfNull(draft);

        if (!IsValidTaskId(draft.Id))
            return PipelineEditResult.Refused(source, $"'{draft.Id}' is not a usable task label.");
        if (Incomplete(draft) is { } missing)
            return PipelineEditResult.Refused(source, missing);

        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var tasks = ReadTasks(source, ast);
        if (tasks.Any(task => string.Equals(task.Id, draft.Id, StringComparison.OrdinalIgnoreCase)))
            return PipelineEditResult.Refused(source, $"This script already has a task called '{draft.Id}'.");

        var lineEnding = DetectLineEnding(source);
        var text = RenderTask(draft, lineEnding);

        int insertAt;
        if (draft.Into is not null)
        {
            // Dropped onto a container rather than beside a task. The statement is written straight
            // into the block, so the gesture is one edit and one undo, and there is no moment where
            // the script holds it at the wrong level.
            var (container, intoElse, notAContainer) = ResolveContainer(tasks, draft.Into);
            if (container is null)
                return PipelineEditResult.Refused(source, notAContainer!);
            if (draft.Kind.NeedsALoop() && !container.Kind.IsLoop() && !InALoop(tasks, container))
                return PipelineEditResult.Refused(source, OnlyInALoop(draft.Kind, container.Id));
            if (ChildInsertionPoint(source, container, intoElse) is not { } point)
                return PipelineEditResult.Refused(source, $"Could not find where inside '{draft.Into}' to put '{draft.Id}'.");

            insertAt = point;
            text = Reindent(text, LabelIndent(source, container.StartOffset) + "    ", lineEnding);
        }
        else if (draft.After is null)
        {
            if (draft.Kind.NeedsALoop())
                return PipelineEditResult.Refused(source, OnlyInALoop(draft.Kind, null));
            insertAt = source.Length;
        }
        else
        {
            var anchor = Find(tasks, draft.After);
            if (anchor is null)
                return PipelineEditResult.Refused(source, $"No task called '{draft.After}' to add after.");

            // BREAK and CONTINUE only mean anything inside a loop, and the engine refuses them
            // anywhere else. Refused here, naming the construct, rather than written into the script
            // for the parser to reject in terms of a keyword the author picked off a palette.
            if (draft.Kind.NeedsALoop() && !InALoop(tasks, anchor))
                return PipelineEditResult.Refused(source, OnlyInALoop(draft.Kind, anchor.Id));

            insertAt = EndOfLine(source, anchor.EndOffset);

            // Adding after a task that lives in a container puts the new one in that container, so
            // it is indented to match rather than left at column zero inside an indented block.
            text = Reindent(text, LabelIndent(source, anchor.StartOffset), lineEnding);
        }

        var prefix = NeedsBlankLineBefore(source, insertAt) ? lineEnding : string.Empty;
        var suffix = insertAt >= source.Length ? string.Empty : lineEnding;
        return Commit(source, Splice(source, insertAt, insertAt, prefix + text + suffix));
    }

    /// <summary>
    /// The reason this draft cannot be written yet, or null.
    ///
    /// <para>Checked before anything is rendered, so a half-filled task never reaches the script and
    /// is never refused later by the parser with a message about syntax the author never typed.</para>
    /// </summary>
    private static string? Incomplete(PipelineTaskDraft draft) => draft.Kind switch
    {
        PipelineTaskKind.Execution when !IsValidTaskId(draft.Connection) =>
            $"'{draft.Connection}' is not a usable connection alias.",
        PipelineTaskKind.Execution when string.IsNullOrWhiteSpace(draft.Body) =>
            "An execution task needs the SQL it runs.",

        _ when draft.Kind.HasSource() && string.IsNullOrWhiteSpace(draft.Source) =>
            $"A {PathNoun(draft.Kind)} task needs a source path.",
        _ when draft.Kind.HasTarget() && string.IsNullOrWhiteSpace(draft.Target) =>
            $"A {PathNoun(draft.Kind)} task needs a target path.",

        PipelineTaskKind.Validation when string.IsNullOrWhiteSpace(draft.Condition) =>
            "A validation task needs a condition to assert.",
        PipelineTaskKind.Validation when string.IsNullOrWhiteSpace(draft.Message) =>
            "A validation task needs the message it fails with.",

        PipelineTaskKind.Notification when !IsValidTaskId(draft.Connection) =>
            $"'{draft.Connection}' is not a usable connection alias.",
        PipelineTaskKind.Notification when string.IsNullOrWhiteSpace(draft.Recipient) =>
            "A notification task needs a recipient.",
        PipelineTaskKind.Notification when string.IsNullOrWhiteSpace(draft.Sender) =>
            "A notification task needs a sender address.",
        PipelineTaskKind.Notification when string.IsNullOrWhiteSpace(draft.Subject) =>
            "A notification task needs a subject.",
        PipelineTaskKind.Notification when string.IsNullOrWhiteSpace(draft.Body) =>
            "A notification task needs a body.",

        PipelineTaskKind.Foreach when !IsValidTaskId((draft.Variable ?? string.Empty).TrimStart('@')) =>
            $"'{draft.Variable}' is not a usable loop variable.",
        PipelineTaskKind.Foreach when string.IsNullOrWhiteSpace(draft.Collection) =>
            "A loop needs something to iterate over.",
        PipelineTaskKind.Foreach when UnusableExpression(draft.Collection!) is { } badCollection =>
            badCollection,

        PipelineTaskKind.If when string.IsNullOrWhiteSpace(draft.Condition) =>
            "A branch needs the condition it tests.",
        PipelineTaskKind.If when UnusableExpression(draft.Condition!) is { } badIf => badIf,

        PipelineTaskKind.While when string.IsNullOrWhiteSpace(draft.Condition) =>
            "A loop needs the condition it repeats on.",
        PipelineTaskKind.While when UnusableExpression(draft.Condition!) is { } badWhile => badWhile,

        PipelineTaskKind.For when !IsValidTaskId((draft.Variable ?? string.Empty).TrimStart('@')) =>
            $"'{draft.Variable}' is not a usable counter variable.",
        PipelineTaskKind.For when string.IsNullOrWhiteSpace(draft.Start) =>
            "A counted loop needs the value it counts from.",
        PipelineTaskKind.For when string.IsNullOrWhiteSpace(draft.End) =>
            "A counted loop needs the value it counts to.",
        PipelineTaskKind.For when UnusableExpression(draft.Start!) is { } badStart => badStart,
        PipelineTaskKind.For when UnusableExpression(draft.End!) is { } badEnd => badEnd,
        PipelineTaskKind.For when !string.IsNullOrWhiteSpace(draft.Step)
            && UnusableExpression(draft.Step!) is { } badStep => badStep,

        PipelineTaskKind.Throw when string.IsNullOrWhiteSpace(draft.Message) =>
            "A throw needs the message it fails with.",

        // A duration the engine cannot read fails the run at the WAITFOR rather than here, and the
        // author gets a parser message about a string they typed into a form.
        PipelineTaskKind.WaitFor when string.IsNullOrWhiteSpace(draft.Delay) =>
            "A wait needs a duration, as hh:mm:ss.",
        PipelineTaskKind.WaitFor when !ClockTime().IsMatch(draft.Delay!.Trim()) =>
            $"'{draft.Delay!.Trim()}' is not a time. Write it as hh:mm:ss.",

        // ── Moving data ──────────────────────────────────────────────────────
        // Every name here is written into the statement as it is typed, so each one has to be a name
        // and nothing more: a table field carrying "; DROP" would write a second statement.
        PipelineTaskKind.Extract or PipelineTaskKind.Load or PipelineTaskKind.Upsert when !IsValidTaskId(draft.Connection) =>
            $"'{draft.Connection}' is not a usable connection alias.",
        PipelineTaskKind.Extract when string.IsNullOrWhiteSpace(draft.Table) =>
            "Reading data needs the table it reads.",
        PipelineTaskKind.Load or PipelineTaskKind.Upsert when string.IsNullOrWhiteSpace(draft.Table) =>
            "Loading data needs the table it writes to.",
        PipelineTaskKind.Extract or PipelineTaskKind.Load or PipelineTaskKind.Upsert when !TableName().IsMatch(draft.Table!.Trim()) =>
            $"'{draft.Table!.Trim()}' is not a table name. Use a name like Orders or dbo.Orders.",
        PipelineTaskKind.Extract when string.IsNullOrWhiteSpace(draft.Target) =>
            "Reading data needs the #temp table it stages the rows in.",
        PipelineTaskKind.Extract when !IsValidTaskId(TempName(draft.Target)) =>
            $"'{draft.Target!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.Load or PipelineTaskKind.Upsert when string.IsNullOrWhiteSpace(draft.Source) =>
            "Loading data needs the #temp table it reads from.",
        PipelineTaskKind.Load or PipelineTaskKind.Upsert when !IsValidTaskId(TempName(draft.Source)) =>
            $"'{draft.Source!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.Extract or PipelineTaskKind.Load or PipelineTaskKind.Upsert
            when ColumnNames(draft.Columns).FirstOrDefault(name => !IsValidTaskId(name)) is { } badColumn =>
            $"'{badColumn}' is not a column name.",
        PipelineTaskKind.Load when ColumnNames(draft.Columns).Count == 0 =>
            "Loading data needs the columns it writes, so rows land in the right place.",
        PipelineTaskKind.Upsert when ColumnNames(draft.Keys).Count == 0 =>
            "An upsert needs the key columns that say which rows already exist.",
        PipelineTaskKind.Upsert when ColumnNames(draft.Keys).FirstOrDefault(name => !IsValidTaskId(name)) is { } badKey =>
            $"'{badKey}' is not a column name.",
        PipelineTaskKind.Extract when !string.IsNullOrWhiteSpace(draft.Condition)
            && UnusableExpression(draft.Condition!) is { } badFilter => badFilter,

        // ── Transforming ─────────────────────────────────────────────────────
        PipelineTaskKind.Reshape or PipelineTaskKind.Join or PipelineTaskKind.Summarise when string.IsNullOrWhiteSpace(draft.Source) =>
            "A transform needs the #temp table it reads.",
        PipelineTaskKind.Reshape or PipelineTaskKind.Join or PipelineTaskKind.Summarise when !IsValidTaskId(TempName(draft.Source)) =>
            $"'{draft.Source!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.Reshape or PipelineTaskKind.Join or PipelineTaskKind.Summarise when string.IsNullOrWhiteSpace(draft.Target) =>
            "A transform needs the #temp table it writes.",
        PipelineTaskKind.Reshape or PipelineTaskKind.Join or PipelineTaskKind.Summarise when !IsValidTaskId(TempName(draft.Target)) =>
            $"'{draft.Target!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.Reshape or PipelineTaskKind.Join or PipelineTaskKind.Summarise
            when ColumnNames(draft.Columns).FirstOrDefault(name => !IsValidTaskId(name)) is { } badPick =>
            $"'{badPick}' is not a column name.",
        PipelineTaskKind.Reshape when !string.IsNullOrWhiteSpace(draft.Derived) && UnusableExpression(draft.Derived!) is { } badDerived =>
            badDerived,
        PipelineTaskKind.Reshape when !string.IsNullOrWhiteSpace(draft.Condition) && UnusableExpression(draft.Condition!) is { } badWhere =>
            badWhere,

        PipelineTaskKind.Join when string.IsNullOrWhiteSpace(draft.Right) =>
            "A join needs the #temp table it joins to.",
        PipelineTaskKind.Join when !IsValidTaskId(TempName(draft.Right)) =>
            $"'{draft.Right!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.Join when JoinKeyword(draft.JoinType) is null =>
            $"'{draft.JoinType}' is not a join this step writes. Use INNER or LEFT.",
        PipelineTaskKind.Join when ColumnNames(draft.Keys).Count == 0 =>
            "A join needs the columns it matches on.",
        PipelineTaskKind.Join when ColumnNames(draft.Keys).FirstOrDefault(name => !IsValidTaskId(name)) is { } badJoinKey =>
            $"'{badJoinKey}' is not a column name.",
        PipelineTaskKind.Join when ColumnNames(draft.Columns).Count == 0 =>
            "A join needs the columns it brings across from the second table.",

        PipelineTaskKind.Summarise when string.IsNullOrWhiteSpace(draft.Measures) =>
            "A summary needs what it measures, such as SUM(Total) AS TotalSales.",
        PipelineTaskKind.Summarise when UnusableExpression(draft.Measures!) is { } badMeasure => badMeasure,

        // ── Checking and tidying ─────────────────────────────────────────────
        PipelineTaskKind.ExpectSchema or PipelineTaskKind.DropTemp when string.IsNullOrWhiteSpace(draft.Source) =>
            draft.Kind == PipelineTaskKind.ExpectSchema
                ? "A schema check needs the #temp table it checks."
                : "Dropping needs the #temp table it frees.",
        PipelineTaskKind.ExpectSchema or PipelineTaskKind.DropTemp when !IsValidTaskId(TempName(draft.Source)) =>
            $"'{draft.Source!.Trim()}' is not a usable #temp table name.",
        PipelineTaskKind.ExpectSchema when SchemaEntries(draft.Schema).Count == 0 =>
            "A schema check needs the columns it expects, such as UserID INT NOT NULL.",
        PipelineTaskKind.ExpectSchema when SchemaEntries(draft.Schema).FirstOrDefault(entry => !SchemaEntry().IsMatch(entry)) is { } badEntry =>
            $"'{badEntry}' is not a column and type. Write it as a name and a type, such as UserName VARCHAR or UserID INT NOT NULL.",

        _ => null,
    };

    /// <summary>
    /// One expected column: a name, a type with an optional size, and optionally NOT NULL. Anything else
    /// is refused rather than written, because each entry goes into the statement as typed.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\s+[A-Za-z][A-Za-z0-9_]*(\(\s*\d+\s*(,\s*\d+\s*)?\))?(\s+NOT\s+NULL)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SchemaEntry();

    /// <summary>
    /// A schema spec split into its entries. Commas inside a type's size — <c>DECIMAL(10,2)</c> — belong
    /// to the type, so the split only happens outside brackets.
    /// </summary>
    private static List<string> SchemaEntries(string? spec)
    {
        var entries = new List<string>();
        var text = spec ?? string.Empty;
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] == '(') depth++;
            else if (i < text.Length && text[i] == ')') depth--;
            else if (i == text.Length || (text[i] == ',' && depth == 0))
            {
                var entry = string.Join(' ', text[start..i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (entry.Length > 0) entries.Add(entry);
                start = i + 1;
            }
        }

        return entries;
    }

    /// <summary>The JOIN a join step writes, or null for one it does not.</summary>
    private static string? JoinKeyword(string? type) => (type ?? "INNER").Trim().ToUpperInvariant() switch
    {
        "" or "INNER" => "INNER JOIN",
        "LEFT" => "LEFT JOIN",
        _ => null,
    };

    /// <summary>A table name, optionally schema- or database-qualified: <c>Orders</c>, <c>dbo.Orders</c>.</summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){0,2}$")]
    private static partial Regex TableName();

    /// <summary>A #temp table's name without its <c>#</c>, however it was typed.</summary>
    private static string TempName(string? name) => (name ?? string.Empty).Trim().TrimStart('#');

    /// <summary>A comma-separated column list, trimmed, blanks dropped.</summary>
    private static List<string> ColumnNames(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>
    /// The statement a draft would write, without writing it.
    ///
    /// <para>This is what the task editor shows while the author fills it in, and it comes from the
    /// same renderer an Add uses — a preview built by a second emitter in the browser would drift from
    /// the one that writes the file, and teach a statement the canvas does not produce.</para>
    /// </summary>
    public PipelineEditResult Preview(PipelineTaskDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!IsValidTaskId(draft.Id))
            return PipelineEditResult.Refused(string.Empty, $"'{draft.Id}' is not a usable task label.");
        if (Incomplete(draft) is { } missing)
            return PipelineEditResult.Refused(string.Empty, missing);

        // Expressions go in as typed, so what they make is read back before it is shown: a preview of
        // a statement the parser rejects would teach syntax that does not exist.
        var rendered = RenderTask(draft, "\n");
        return TryParse(rendered, out _, out var parseError)
            ? PipelineEditResult.Ok(rendered)
            : PipelineEditResult.Refused(string.Empty, parseError);
    }

    /// <summary>What to call a path-carrying kind in a message the author reads.</summary>
    private static string PathNoun(PipelineTaskKind kind) =>
        kind.ToString().Contains("Directory", StringComparison.Ordinal) ? "directory" : "file";

    [GeneratedRegex(@"^\d{1,3}:[0-5]?\d:[0-5]?\d(\.\d{1,3})?$")]
    private static partial Regex ClockTime();

    /// <summary>Removes a task and the label that names it.</summary>
    public PipelineEditResult Remove(string? script, string id)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var task = Find(ReadTasks(source, ast), id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");
        if (GotoTargets(ast).Contains(task.Id))
            return PipelineEditResult.Refused(source, $"'{task.Id}' is a GOTO target; removing it would break the jump.");

        var lineEnding = DetectLineEnding(source);
        var (start, end) = RemovableSpan(source, task);
        var committed = Commit(source, Splice(source, start, end, CutReplacement(source, start, lineEnding)));

        // A gate reading the status of a task that is no longer in the script would fail the run on
        // a line the author never wrote, so the edges that watched it come out with it.
        return committed.Applied ? Normalize(source, committed.Script) : committed;
    }

    /// <summary>
    /// Moves a task so it runs after <paramref name="afterId"/>, or first when that is null.
    ///
    /// <para>This is what "connect" means for a sequential flow: order in the script is the
    /// dependency. The task's own bytes are relocated, not regenerated, so a hand-formatted body
    /// comes out of a move exactly as it went in.</para>
    /// </summary>
    public PipelineEditResult Move(string? script, string id, string? afterId)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var tasks = ReadTasks(source, ast);
        var task = Find(tasks, id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");

        if (string.Equals(id, afterId, StringComparison.OrdinalIgnoreCase))
            return PipelineEditResult.Refused(source, "A task cannot be moved after itself.");
        if (GotoTargets(ast).Contains(task.Id))
            return PipelineEditResult.Refused(source, $"'{task.Id}' is a GOTO target; moving it would change where the jump lands.");

        PipelineTask? anchor = null;
        if (afterId is not null)
        {
            anchor = Find(tasks, afterId);
            if (anchor is null) return PipelineEditResult.Refused(source, $"No task called '{afterId}' to move after.");

            // A reorder puts a task next to another; it never changes which block it is in. Sliding
            // a task into a container as a side effect of "run after this one" would silently give
            // it a scope — a transaction, or worse a PARALLEL branch — that nobody asked for.
            if (!SameScope(task, anchor))
                return PipelineEditResult.Refused(source, CrossScope(task, anchor, "reordered"));
        }
        else if (task.Container is not null)
        {
            return PipelineEditResult.Refused(source,
                $"'{task.Id}' is inside '{task.Container}'. Move it out of the block before running it first.");
        }

        var lineEnding = DetectLineEnding(source);
        var (start, end) = RemovableSpan(source, task);

        // Relocate exactly what the span covers — declaration included — rather than the statement
        // alone, so a task keeps what it waits on when it is dragged somewhere else.
        var moved = source[start..end].Trim('\r', '\n');

        var insertAt = anchor is null ? FirstTaskAnchor(source, tasks) : EndOfLine(source, anchor.EndOffset);
        if (insertAt >= start && insertAt <= end)
            return PipelineEditResult.Ok(source); // Already in that position; moving it would be a no-op edit.

        var replacement = CutReplacement(source, start, lineEnding);
        var cut = Splice(source, start, end, replacement);
        var at = insertAt > end ? insertAt - (end - start) + replacement.Length : insertAt;

        // Land on the start of a line. The first task's anchor can be the break that ends the line
        // above it, when no blank line separates the two.
        if (at > 0 && at < cut.Length && (cut[at] is '\r' or '\n') && cut[at - 1] != '\n') at = EndOfLine(cut, at);

        // A blank line goes with the task only where the script already puts one between tasks, and
        // a file that does not end in a newline gets one before the payload rather than running into it.
        var blankBelow = at < cut.Length && (cut[at] is '\r' or '\n');
        var payload = (at > 0 && cut[at - 1] != '\n' ? lineEnding : string.Empty)
            + (blankBelow ? lineEnding : string.Empty)
            + moved + lineEnding;

        return Commit(source, Tidy(Splice(cut, at, at, payload), lineEnding));
    }

    /// <summary>
    /// What a removed task's span is replaced with. The span starts at the line break above the
    /// task; when that break ends a blank line, taking it closes the gap, but when it ends the line
    /// of the statement above, that statement needs it back or the next line runs onto it.
    /// </summary>
    private static string CutReplacement(string script, int start, string lineEnding) =>
        start > 0 && script[start - 1] != '\n' ? lineEnding : string.Empty;

    /// <summary>
    /// Relabels a task, repoints its connection, or replaces its body. Null leaves that part alone,
    /// and each part is written over its own token run, so changing a label does not reflow a body.
    /// </summary>
    /// <param name="fields">
    /// Any other field of the task, by the name <see cref="PipelineTask.Fields"/> reports it under —
    /// <c>source</c>, <c>condition</c>, <c>message</c>, … A null value leaves that field alone. A name
    /// the task does not report is refused rather than ignored: it is not written in a form this can
    /// rewrite without losing something, and a form that dropped it would look like it had worked.
    /// </param>
    public PipelineEditResult Update(
        string? script,
        string id,
        string? newId = null,
        string? connection = null,
        string? body = null,
        string? variable = null,
        string? collection = null,
        IReadOnlyDictionary<string, string?>? fields = null)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var tasks = ReadTasks(source, ast);
        var task = Find(tasks, id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");

        if (newId is not null)
        {
            if (!IsValidTaskId(newId))
                return PipelineEditResult.Refused(source, $"'{newId}' is not a usable task label.");
            if (!string.Equals(newId, task.Id, StringComparison.OrdinalIgnoreCase)
                && tasks.Any(other => string.Equals(other.Id, newId, StringComparison.OrdinalIgnoreCase)))
                return PipelineEditResult.Refused(source, $"This script already has a task called '{newId}'.");
            if (GotoTargets(ast).Contains(task.Id))
                return PipelineEditResult.Refused(source, $"'{task.Id}' is a GOTO target; renaming it would break the jump.");
        }
        if (connection is not null && !IsValidTaskId(connection))
            return PipelineEditResult.Refused(source, $"'{connection}' is not a usable connection alias.");

        // A rename changes the status variable the guard writes and the gate reads. The wrappers
        // come off first and the normalisation puts them back under the new name; rewriting them in
        // place would mean editing several spans whose offsets all move as the label changes length,
        // which is exactly the shape of edit this service exists to avoid.
        if (newId is not null
            && !string.Equals(newId, task.Id, StringComparison.OrdinalIgnoreCase)
            && (task.Guarded || task.Gate is not null)
            && task.InnerStart >= 0
            && task.StatementStart >= 0)
        {
            var lineEnding = DetectLineEnding(source);
            var unwrapped = Splice(
                source,
                task.StatementStart,
                task.EndOffset,
                ComposeStatement(source[task.InnerStart..task.InnerEnd], null, null, lineEnding, LabelIndent(source, task.StartOffset)));

            // The status DECLARE names the old label too, and it sits above the statement, so its
            // span survives the splice above and is removed second.
            var bare = Commit(source, WriteStatusDeclaration(unwrapped, task, guarded: false, lineEnding));
            if (!bare.Applied) return PipelineEditResult.Refused(source, bare.Error!);

            var renamed = Update(bare.Script, id, newId, connection, body, variable, collection, fields);
            return renamed.Applied
                ? renamed
                : PipelineEditResult.Refused(source, renamed.Error ?? "The rename could not be applied.");
        }

        // Every kind but these two has its fields found as spans in its own statement. The two keep
        // the paths they had: an execution task's body is a block, and a loop's header is read by
        // LoopHeaderSpans, and both were rewriting in place before the other kinds could.
        var requested = (fields ?? new Dictionary<string, string?>())
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (task.Kind is not (PipelineTaskKind.Execution or PipelineTaskKind.Foreach))
        {
            if (connection is not null) requested["connection"] = connection;
            if (body is not null) requested["body"] = body;
            if (variable is not null) requested["variable"] = variable;
            if (collection is not null) requested["collection"] = collection;
            return UpdateFields(source, task, newId, requested);
        }
        if (requested.Count > 0)
            return PipelineEditResult.Refused(source, NotEditableHere(task, requested.Keys.First()));

        // A loop's header is its own thing: the variable and the collection sit between FOREACH and
        // the BEGIN that opens the body, and neither is one of the three runs a leaf task has.
        if (task.Kind == PipelineTaskKind.Foreach)
        {
            if (variable is not null && !IsValidTaskId(variable.TrimStart('@')))
                return PipelineEditResult.Refused(source, $"'{variable}' is not a usable loop variable.");
            if (collection is { } text && (string.IsNullOrWhiteSpace(text) || UnusableExpression(text) is not null))
                return PipelineEditResult.Refused(source, UnusableExpression(text) ?? "A loop needs something to iterate over.");
            return UpdateLoop(source, task, newId, variable, collection);
        }

        var slice = source[task.StartOffset..task.EndOffset];
        var spans = TokenSpans(slice, task.StartOffset);
        if (spans is null)
            return PipelineEditResult.Refused(source, $"Could not locate the parts of '{task.Id}' in the script.");

        // Applied back to front so an earlier replacement cannot shift a later offset.
        var edits = new List<(int Start, int End, string Text)>();
        if (newId is not null) edits.Add((spans.Value.LabelStart, spans.Value.LabelEnd, newId));
        if (connection is not null) edits.Add((spans.Value.ConnectionStart, spans.Value.ConnectionEnd, connection));
        // The editor sends the body back with every edit, a rename included, exactly as Read reported
        // it. Unchanged, it is not rewritten: the author's bytes stay the author's.
        if (body is not null && SameText(body, task.Body)) body = null;
        if (body is not null)
        {
            var lineEnding = DetectLineEnding(source);
            edits.Add((spans.Value.BodyStart, spans.Value.BodyEnd, RenderBody(body, lineEnding)));
        }
        if (edits.Count == 0) return PipelineEditResult.Ok(source);

        var patched = source;
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
            patched = Splice(patched, edit.Start, edit.End, edit.Text);

        var committed = Commit(source, patched);
        if (!committed.Applied || newId is null || string.Equals(newId, task.Id, StringComparison.OrdinalIgnoreCase))
            return committed;

        // The edges that named the old label follow it. Dropping them instead would silently undo
        // work the author did on the canvas, and leaving them would strand a gate on a name the
        // script no longer has.
        return Normalize(source, Repoint(committed.Script, task.Id, newId));
    }

    /// <summary>Relabels a loop, renames its variable, or repoints what it iterates over.</summary>
    private PipelineEditResult UpdateLoop(
        string source,
        PipelineTask task,
        string? newId,
        string? variable,
        string? collection)
    {
        if (LoopHeaderSpans(source, task.InnerStart, task.InnerEnd) is not { } header)
            return PipelineEditResult.Refused(source, $"Could not locate the header of '{task.Id}' in the script.");

        // Applied back to front so an earlier replacement cannot shift a later offset.
        var edits = new List<(int Start, int End, string Text)>();
        if (newId is not null) edits.Add((task.StartOffset, task.StartOffset + task.Id.Length, newId));
        if (variable is not null)
            edits.Add((header.VariableStart, header.VariableEnd, "@" + variable.TrimStart('@')));
        if (collection is not null)
            edits.Add((header.CollectionStart, header.CollectionEnd, collection.Trim() + " "));
        if (edits.Count == 0) return PipelineEditResult.Ok(source);

        var patched = source;
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
            patched = Splice(patched, edit.Start, edit.End, edit.Text);

        var committed = Commit(source, patched);
        if (!committed.Applied || newId is null || string.Equals(newId, task.Id, StringComparison.OrdinalIgnoreCase))
            return committed;

        return Normalize(source, Repoint(committed.Script, task.Id, newId));
    }

    // ── Fields ───────────────────────────────────────────────────────────────

    /// <summary>How a field is written: a string literal, an expression, a name, or a variable.</summary>
    private enum FieldForm { Literal, Expression, Name, Variable }

    /// <summary>
    /// One editable field: where its text is, how it is written, and what it holds now.
    /// <c>RemoveStart</c> is where a removal starts, for an optional clause whose keyword goes with it.
    /// </summary>
    private readonly record struct FieldSpan(int Start, int End, FieldForm Form, string Value, int RemoveStart);

    private static string NotEditableHere(PipelineTask task, string name) =>
        $"The {name} of '{task.Id}' is not written in a form this editor can rewrite without losing "
        + "something. Edit it in the script.";

    /// <summary>
    /// What the editor may offer: every field found as a span, and a FOR loop's STEP as empty when
    /// there is none yet but somewhere to write one.
    /// </summary>
    private static IReadOnlyDictionary<string, string> OfferedFields(string script, PipelineTask task)
    {
        var fields = FieldSpans(script, task, out var stepAnchor)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
        if (stepAnchor >= 0) fields["step"] = string.Empty;
        return fields;
    }

    private static IReadOnlyDictionary<string, string> LoopFields(PipelineTask loop)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (loop.Variable is { } variable) fields["variable"] = variable;
        if (loop.Collection is { } collection) fields["collection"] = collection;
        return fields;
    }

    /// <summary>
    /// Rewrites the named fields of a task, and its label when <paramref name="newId"/> says so, each
    /// over its own span. Nothing is regenerated: the statement keeps every token no field names.
    /// </summary>
    private PipelineEditResult UpdateFields(string source, PipelineTask task, string? newId, IReadOnlyDictionary<string, string?> requested)
    {
        var spans = FieldSpans(source, task, out var stepAnchor);
        var edits = new List<(int Start, int End, string Text)>();
        if (newId is not null) edits.Add((task.StartOffset, task.StartOffset + task.Id.Length, newId));

        foreach (var (name, requestedValue) in requested)
        {
            var value = requestedValue ?? string.Empty;
            var blank = string.IsNullOrWhiteSpace(value);

            if (!spans.TryGetValue(name, out var span))
            {
                // A FOR loop's STEP is optional, so an absent one is somewhere to add a clause.
                if (name == "step" && task.Kind == PipelineTaskKind.For && stepAnchor >= 0)
                {
                    if (blank) continue;
                    if (UnusableFieldExpression("step", value) is { } badStep) return PipelineEditResult.Refused(source, badStep);
                    edits.Add((stepAnchor, stepAnchor, " STEP " + value.Trim()));
                    continue;
                }

                return PipelineEditResult.Refused(source, NotEditableHere(task, name));
            }

            if (blank)
            {
                if (name == "step")
                {
                    edits.Add((span.RemoveStart, span.End, string.Empty));
                    continue;
                }

                return PipelineEditResult.Refused(source, $"The {name} of '{task.Id}' cannot be empty.");
            }

            switch (span.Form)
            {
                case FieldForm.Literal:
                    edits.Add((span.Start, span.End, Literal(value)));
                    break;
                case FieldForm.Expression:
                    if (UnusableFieldExpression(name, value) is { } bad) return PipelineEditResult.Refused(source, bad);
                    edits.Add((span.Start, span.End, value.Trim()));
                    break;
                case FieldForm.Name:
                    if (!IsValidTaskId(value.Trim())) return PipelineEditResult.Refused(source, $"'{value}' is not a usable {name} name.");
                    edits.Add((span.Start, span.End, value.Trim()));
                    break;
                case FieldForm.Variable:
                    if (!IsValidTaskId(value.Trim().TrimStart('@'))) return PipelineEditResult.Refused(source, $"'{value}' is not a usable variable.");
                    edits.Add((span.Start, span.End, "@" + value.Trim().TrimStart('@')));
                    break;
            }
        }

        if (edits.Count == 0) return PipelineEditResult.Ok(source);

        // Applied back to front so an earlier replacement cannot shift a later offset.
        var patched = source;
        foreach (var edit in edits.OrderByDescending(edit => edit.Start))
            patched = Splice(patched, edit.Start, edit.End, edit.Text);

        var committed = Commit(source, patched);
        if (!committed.Applied || newId is null || string.Equals(newId, task.Id, StringComparison.OrdinalIgnoreCase))
            return committed;

        return Normalize(source, Repoint(committed.Script, task.Id, newId));
    }

    /// <summary>
    /// The reason an expression cannot be written into a field, or null. A terminator or a comment
    /// opener would not stay inside the statement it was typed into.
    /// </summary>
    private static string? UnusableFieldExpression(string name, string expression) =>
        expression.Contains(';', StringComparison.Ordinal) ? $"The {name} cannot contain ';'."
        : expression.Contains("--", StringComparison.Ordinal) || expression.Contains("/*", StringComparison.Ordinal)
            ? $"The {name} cannot contain a comment."
        : null;

    /// <summary>
    /// The fields of a task's statement that can be rewritten in place, found as exact token spans.
    ///
    /// <para>Conservative by construction. A literal field counts only when it is one string literal
    /// standing alone in its clause — not the first of a list, not part of an expression — because
    /// only then does replacing that token change the field and nothing else. An expression field
    /// runs to the keyword that ends its clause, at bracket depth zero, so a subquery is part of it.</para>
    /// </summary>
    /// <param name="stepAnchor">For a FOR loop with no STEP: where one would be written. Otherwise -1.</param>
    private static Dictionary<string, FieldSpan> FieldSpans(string script, PipelineTask task, out int stepAnchor)
    {
        stepAnchor = -1;
        var fields = new Dictionary<string, FieldSpan>(StringComparer.Ordinal);
        if (ContainerTokens(script, task) is not { } tokens || tokens.Count == 0) return fields;

        var origin = task.InnerStart;
        var count = tokens.Count;
        while (count > 0 && tokens[count - 1].Type is TokenType.SEMICOLON or TokenType.EOF) count--;

        bool IsKeyword(int i) => tokens[i].Type < TokenType.IDENTIFIER ||
            (task.Kind == PipelineTaskKind.DeleteDirectoryContents && i == 2 &&
             tokens[i].Type == TokenType.IDENTIFIER && tokens[i].Value.Equals("CONTENTS", StringComparison.OrdinalIgnoreCase));

        // A literal that is the whole value of its clause: a keyword or nothing before it, and a
        // keyword or the end of the statement after it.
        bool LiteralAt(int i) =>
            i > 0 && i < count
            && tokens[i].Type == TokenType.STRING_LITERAL
            && IsKeyword(i - 1)
            && (i + 1 >= count || IsKeyword(i + 1));

        void Add(string name, int first, int last, FieldForm form, int removeStart = -1)
        {
            if (first < 0 || last < first || last >= count) return;
            var start = origin + tokens[first].Offset;
            var end = origin + tokens[last].EndOffset;
            var text = script[start..end];
            var value = form == FieldForm.Literal ? Unquote(text) : text.Trim();
            fields[name] = new FieldSpan(start, end, form, value, removeStart < 0 ? start : removeStart);
        }

        // The first index at or after `from`, below `until`, at bracket depth zero, where `match` holds.
        int AtDepthZero(int from, int until, Func<Token, bool> match)
        {
            var depth = 0;
            for (var i = from; i < until; i++)
            {
                if (depth == 0 && match(tokens[i])) return i;
                if (tokens[i].Type is TokenType.LPAREN or TokenType.CASE) depth++;
                else if (tokens[i].Type is TokenType.RPAREN or TokenType.END && depth > 0) depth--;
            }

            return -1;
        }

        switch (task.Kind)
        {
            case var kind when kind.HasSource():
                {
                    // The verb is keywords; the source is the first thing after it.
                    var source = 0;
                    while (source < count && IsKeyword(source)) source++;
                    if (LiteralAt(source)) Add("source", source, source, FieldForm.Literal);
                    if (kind.HasTarget())
                    {
                        var to = AtDepthZero(source, count, token => token.Type == TokenType.TO);
                        if (to > 0 && LiteralAt(to + 1)) Add("target", to + 1, to + 1, FieldForm.Literal);
                    }

                    break;
                }

            case PipelineTaskKind.Validation:
                {
                    var comma = AtDepthZero(1, count, token => token.Type == TokenType.COMMA);
                    Add("condition", 1, (comma < 0 ? count : comma) - 1, FieldForm.Expression);
                    if (comma > 0 && comma + 2 == count && tokens[comma + 1].Type == TokenType.STRING_LITERAL)
                        Add("message", comma + 1, comma + 1, FieldForm.Literal);
                    break;
                }

            case PipelineTaskKind.Notification:
                {
                    var clauses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["TO"] = "recipient",
                        ["FROM"] = "sender",
                        ["SUBJECT"] = "subject",
                        ["BODY"] = "body",
                    };
                    for (var i = 0; i < count; i++)
                    {
                        if (clauses.TryGetValue(tokens[i].Value, out var name) && !fields.ContainsKey(name) && LiteralAt(i + 1))
                            Add(name, i + 1, i + 1, FieldForm.Literal);
                        if (tokens[i].Type == TokenType.AT && i + 1 < count && tokens[i + 1].Type == TokenType.IDENTIFIER
                            && (i + 2 >= count || IsKeyword(i + 2)))
                            Add("connection", i + 1, i + 1, FieldForm.Name);
                    }

                    break;
                }

            case PipelineTaskKind.If or PipelineTaskKind.While:
                {
                    var opener = FirstBlockOpener(tokens);
                    if (opener > 1) Add("condition", 1, opener - 1, FieldForm.Expression);
                    break;
                }

            case PipelineTaskKind.For:
                {
                    var opener = FirstBlockOpener(tokens);
                    if (opener < 0 || count < 2 || tokens[1].Type != TokenType.VARIABLE) break;
                    Add("variable", 1, 1, FieldForm.Variable);

                    var equals = AtDepthZero(2, opener, token => token.Type == TokenType.EQUALS);
                    var to = equals < 0 ? -1 : AtDepthZero(equals + 1, opener, token => token.Type == TokenType.TO);
                    if (to < 0) break;
                    var step = AtDepthZero(to + 1, opener, token => token.Type == TokenType.STEP);

                    Add("start", equals + 1, to - 1, FieldForm.Expression);
                    var endLast = (step < 0 ? opener : step) - 1;
                    Add("end", to + 1, endLast, FieldForm.Expression);
                    if (step > 0)
                        Add("step", step + 1, opener - 1, FieldForm.Expression, origin + tokens[endLast].EndOffset);
                    else if (endLast > to)
                        stepAnchor = origin + tokens[endLast].EndOffset;
                    break;
                }

            case PipelineTaskKind.Throw:
                if (count == 2 && LiteralAt(1)) Add("message", 1, 1, FieldForm.Literal);
                break;

            case PipelineTaskKind.WaitFor:
                if (count == 3 && LiteralAt(2)) Add("delay", 2, 2, FieldForm.Literal);
                break;
        }

        return fields;
    }

    /// <summary>The text of a single-quoted literal, with its doubled quotes undone.</summary>
    private static string Unquote(string literal)
    {
        var text = literal.StartsWith("N'", StringComparison.OrdinalIgnoreCase) ? literal[1..] : literal;
        return text.Length >= 2 && text[0] == '\'' && text[^1] == '\''
            ? text[1..^1].Replace("''", "'", StringComparison.Ordinal)
            : text;
    }

    // ── Containers ───────────────────────────────────────────────────────────

    /// <summary>
    /// Moves a task into a container, or out to the level the container sits on.
    ///
    /// <para>The task's own bytes are relocated and re-indented, never regenerated, so a
    /// hand-formatted body comes out of a nesting exactly as it went in — the same guarantee a
    /// reorder gives.</para>
    ///
    /// <para>A <c>PARALLEL</c> container is the one place where a declared dependency and the
    /// container disagree: its children start at the same time, so one of them cannot wait for
    /// another. Nesting is refused rather than silently dropping the declaration, because a canvas
    /// that quietly deleted an edge the author drew is worse than one that says why it cannot.</para>
    /// </summary>
    /// <param name="containerId">The container to move into, or null to move out to the top level.</param>
    public PipelineEditResult Nest(string? script, string id, string? containerId)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var tasks = ReadTasks(source, ast);
        var task = Find(tasks, id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");
        if (GotoTargets(ast).Contains(task.Id))
            return PipelineEditResult.Refused(source, $"'{task.Id}' is a GOTO target; moving it would change where the jump lands.");

        var lineEnding = DetectLineEnding(source);
        int insertAt;
        string indent;

        if (containerId is null)
        {
            if (task.Container is null) return PipelineEditResult.Ok(source);
            var parent = FindContainer(tasks, task.Container);
            if (parent is null) return PipelineEditResult.Refused(source, $"Could not find what '{task.Id}' is inside.");

            // Moving out lands the task beside its container. That is still inside a loop when the
            // container itself is in one — a BREAK in an IF inside a WHILE may leave the IF — and it
            // is not when the container was the loop.
            if (task.Kind.NeedsALoop() && !InALoop(tasks, parent))
                return PipelineEditResult.Refused(source, OnlyInALoop(task.Kind, null));
            insertAt = EndOfLine(source, parent.EndOffset);
            indent = LabelIndent(source, parent.StartOffset);
        }
        else
        {
            var (container, intoElse, notAContainer) = ResolveContainer(tasks, containerId);
            if (container is null) return PipelineEditResult.Refused(source, notAContainer!);
            if (string.Equals(container.Id, task.Id, StringComparison.OrdinalIgnoreCase))
                return PipelineEditResult.Refused(source, "A container cannot hold itself.");
            if (Encloses(tasks, task.Id, container.Id))
                return PipelineEditResult.Refused(source, $"'{container.Id}' is already inside '{task.Id}'.");
            if (string.Equals(task.Container, containerId, StringComparison.OrdinalIgnoreCase))
                return PipelineEditResult.Ok(source);
            if (container.Kind == PipelineTaskKind.Parallel && ConcurrentWithADeclaredEdge(tasks, task, container.Id) is { } clash)
                return PipelineEditResult.Refused(source, clash);
            if (task.Kind.NeedsALoop() && !container.Kind.IsLoop() && !InALoop(tasks, container))
                return PipelineEditResult.Refused(source, OnlyInALoop(task.Kind, container.Id));

            if (ChildInsertionPoint(source, container, intoElse) is not { } point)
                return PipelineEditResult.Refused(source, $"Could not find where inside '{containerId}' to put '{task.Id}'.");

            insertAt = point;
            indent = LabelIndent(source, container.StartOffset) + "    ";
        }

        var (start, end) = RemovableSpan(source, task);
        if (insertAt >= start && insertAt <= end) return PipelineEditResult.Ok(source);

        var moved = Reindent(source[start..end].Trim('\r', '\n'), indent, lineEnding);

        // The span a task travels with takes the line break above it too, so the cut leaves one
        // behind — without it the statements either side of the hole run together on one line. Both
        // anchors are the start of a line, the container's closing token or the line after the
        // container itself, so the payload carries its own trailing break.
        var cut = Splice(source, start, end, lineEnding);
        var shift = end - start - lineEnding.Length;
        var at = Math.Clamp(insertAt > end ? insertAt - shift : insertAt, 0, cut.Length);

        // At the end of a file that does not end in a newline there is no line to land on, so the
        // payload opens one rather than running into the statement above it.
        var payload = (at > 0 && cut[at - 1] != '\n' ? lineEnding : string.Empty) + moved + lineEnding;

        var committed = Commit(source, Tidy(Splice(cut, at, at, payload), lineEnding));
        return committed.Applied ? Normalize(source, committed.Script) : committed;
    }

    /// <summary>True when both tasks sit directly in the same block, the top level included.</summary>
    private static bool SameScope(PipelineTask left, PipelineTask right) =>
        string.Equals(left.Container, right.Container, StringComparison.OrdinalIgnoreCase);

    private static string CrossScope(PipelineTask left, PipelineTask right, string what) =>
        $"'{left.Id}' is {Where(left)} and '{right.Id}' is {Where(right)}, "
        + $"so they cannot be {what} against each other. Move one so they sit in the same block.";

    private static string Where(PipelineTask task) => task.Container switch
    {
        null => "at the top level",
        var scope when SplitScope(scope).Else => $"in the ELSE of '{SplitScope(scope).Owner}'",
        var scope => $"inside '{scope}'",
    };

    /// <summary>True when <paramref name="outerId"/> holds <paramref name="innerId"/>, at any depth.</summary>
    private static bool Encloses(IReadOnlyList<PipelineTask> tasks, string outerId, string innerId)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A container name may be an IF's ELSE branch, which belongs to the IF itself.
        var current = FindContainer(tasks, Find(tasks, innerId)?.Container);
        while (current is not null && seen.Add(current.Id))
        {
            if (string.Equals(current.Id, outerId, StringComparison.OrdinalIgnoreCase)) return true;
            current = FindContainer(tasks, current.Container);
        }

        return false;
    }

    /// <summary>
    /// The reason a task cannot join this <c>PARALLEL</c>, or null.
    ///
    /// <para>Branches of a <c>PARALLEL</c> all start together, so one branch waiting for another is
    /// not something the block can express. The declaration and the container would contradict each
    /// other, and the canvas would be drawing an order the engine does not keep.</para>
    /// </summary>
    private static string? ConcurrentWithADeclaredEdge(IReadOnlyList<PipelineTask> tasks, PipelineTask task, string containerId)
    {
        var siblings = tasks
            .Where(other => string.Equals(other.Container, containerId, StringComparison.OrdinalIgnoreCase))
            .Select(other => other.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var waitsOn = task.DependsOn.FirstOrDefault(dependency => siblings.Contains(dependency.Id));
        if (waitsOn is not null)
            return $"'{task.Id}' waits for '{waitsOn.Id}', which is already in '{containerId}'. "
                + "Branches of a PARALLEL block all start together, so remove the dependency first.";

        var waitedOnBy = tasks.FirstOrDefault(other =>
            siblings.Contains(other.Id)
            && other.DependsOn.Any(dependency => string.Equals(dependency.Id, task.Id, StringComparison.OrdinalIgnoreCase)));
        if (waitedOnBy is not null)
            return $"'{waitedOnBy.Id}' in '{containerId}' waits for '{task.Id}'. "
                + "Branches of a PARALLEL block all start together, so remove the dependency first.";

        return null;
    }

    /// <summary>
    /// Where a new child goes inside a container: at the end of its body.
    ///
    /// <para>Found by re-lexing the container's own slice and counting block depth, so a child whose
    /// pushed-down SQL contains <c>BEGIN</c>, <c>END</c>, or the word <c>COMMIT</c> cannot be
    /// mistaken for the container's own closing token.</para>
    /// </summary>
    /// <param name="intoElse">For an IF: the end of its ELSE body rather than its IF body.</param>
    private static int? ChildInsertionPoint(string script, PipelineTask container, bool intoElse = false)
    {
        if (ContainerTokens(script, container) is not { } tokens) return null;
        var start = container.InnerStart;

        // A transaction scope ends its child region at the COMMIT, not at the block's END: anything
        // written after the commit is outside the atomic unit the author asked for.
        if (container.Kind == PipelineTaskKind.Transaction)
        {
            var commit = IndexAtTopOfBlock(tokens, TokenType.COMMIT);
            return commit < 0 ? null : StartOfLine(script, start + tokens[commit].Offset);
        }

        if (intoElse)
        {
            return IfBranches(tokens) is { ElseClose: >= 0 } branches
                ? StartOfLine(script, start + tokens[branches.ElseClose].Offset)
                : null;
        }

        var opener = FirstBlockOpener(tokens);
        var closer = opener < 0 ? -1 : MatchingCloser(tokens, opener);
        return closer < 0 ? null : StartOfLine(script, start + tokens[closer].Offset);
    }

    /// <summary>A container's own statement, lexed on its own so offsets are relative to <c>InnerStart</c>.</summary>
    private static List<Token>? ContainerTokens(string script, PipelineTask container)
    {
        var start = container.InnerStart;
        var end = container.InnerEnd;
        if (start < 0 || end <= start || end > script.Length) return null;

        try
        {
            return new Lexer(script[start..end]).Tokenize();
        }
        catch
        {
            return null;
        }
    }

    private static int FirstBlockOpener(List<Token> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (IsBlockOpener(tokens, i)) return i;
        }

        return -1;
    }

    /// <summary>
    /// The <c>END</c> that closes the block opened at <paramref name="opener"/>, or -1.
    ///
    /// <para>A <c>CASE … END</c> expression also ends in <c>END</c>. Counted as a block closer, one in
    /// the body would end the block early and put a new task in the middle of the statement.</para>
    /// </summary>
    private static int MatchingCloser(List<Token> tokens, int opener)
    {
        var depth = 0;
        var cases = 0;
        for (var i = opener; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.CASE) cases++;
            else if (IsBlockOpener(tokens, i)) depth++;
            else if (IsBlockCloser(tokens, i))
            {
                if (cases > 0) cases--;
                else if (--depth == 0) return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Where an IF's two bodies close, as token indexes. <c>ElseClose</c> is -1 when there is no ELSE
    /// body the canvas can own; <c>HasElseKeyword</c> says whether any ELSE follows at all, which is
    /// what decides whether another one can be added.
    /// </summary>
    private readonly record struct IfBranchTokens(int IfClose, bool HasElseKeyword, int ElseClose);

    private static IfBranchTokens? IfBranches(List<Token> tokens)
    {
        var ifOpen = FirstBlockOpener(tokens);
        if (ifOpen < 0) return null;
        var ifClose = MatchingCloser(tokens, ifOpen);
        if (ifClose < 0) return null;

        var next = ifClose + 1;
        if (next >= tokens.Count || tokens[next].Type != TokenType.ELSE)
            return new IfBranchTokens(ifClose, false, -1);

        // ELSE IF is a chain, and ELSE without BEGIN is a single statement: neither is a body the
        // canvas can name, so both are reported as "has an ELSE" without one to drop into.
        var elseOpen = next + 1;
        if (elseOpen >= tokens.Count || !IsBlockOpener(tokens, elseOpen))
            return new IfBranchTokens(ifClose, true, -1);

        return new IfBranchTokens(ifClose, true, MatchingCloser(tokens, elseOpen));
    }

    /// <summary>
    /// Gives an IF an empty <c>ELSE BEGIN … END</c>, written straight after its IF body.
    ///
    /// <para>An insertion into the author's bytes, not a rewrite of the IF: the condition, the body,
    /// and everything else in the file come through unchanged, and <see cref="RemoveElse"/> takes
    /// back out exactly what this put in.</para>
    /// </summary>
    public PipelineEditResult AddElse(string? script, string id)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var task = Find(ReadTasks(source, ast), id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");
        if (task.Kind != PipelineTaskKind.If)
            return PipelineEditResult.Refused(source, $"'{task.Id}' is not an IF, so it cannot have an ELSE.");

        if (ContainerTokens(source, task) is not { } tokens || IfBranches(tokens) is not { } branches)
            return PipelineEditResult.Refused(source, $"Could not find where the IF body of '{task.Id}' ends.");
        if (branches.HasElseKeyword)
            return PipelineEditResult.Refused(source, $"'{task.Id}' already has an ELSE.");

        var lineEnding = DetectLineEnding(source);
        var indent = LeadingWhitespace(source, task.InnerStart);
        var at = task.InnerStart + tokens[branches.IfClose].EndOffset;
        var text = $"{lineEnding}{indent}ELSE{lineEnding}{indent}BEGIN{lineEnding}{indent}END";

        return Commit(source, Splice(source, at, at, text));
    }

    /// <summary>
    /// Takes an empty ELSE off an IF.
    ///
    /// <para>Only an empty one. Removing a branch that holds work would delete that work as a side
    /// effect of a structural edit, so the author moves it out first — and a branch holding nothing
    /// but a comment is not empty either, because the comment is theirs.</para>
    /// </summary>
    public PipelineEditResult RemoveElse(string? script, string id)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var tasks = ReadTasks(source, ast);
        var task = Find(tasks, id);
        if (task is null) return PipelineEditResult.Refused(source, $"No task called '{id}'.");
        if (task.Kind != PipelineTaskKind.If || !task.HasElse)
            return PipelineEditResult.Refused(source, $"'{task.Id}' has no ELSE to remove.");

        if (ContainerTokens(source, task) is not { } tokens || IfBranches(tokens) is not { ElseClose: >= 0 } branches)
            return PipelineEditResult.Refused(source, $"Could not find the ELSE of '{task.Id}'.");

        var inside = tasks.Where(child => string.Equals(child.Container, ElseScope(task.Id), StringComparison.OrdinalIgnoreCase)).ToList();
        if (inside.Count > 0)
        {
            return PipelineEditResult.Refused(source,
                $"The ELSE of '{task.Id}' still holds {string.Join(", ", inside.Select(child => $"'{child.Id}'"))}. "
                + "Move them out before removing it.");
        }

        var bodyStart = task.InnerStart + tokens[branches.IfClose + 2].EndOffset;
        var bodyEnd = task.InnerStart + tokens[branches.ElseClose].Offset;
        if (!string.IsNullOrWhiteSpace(source[bodyStart..bodyEnd]))
            return PipelineEditResult.Refused(source, $"The ELSE of '{task.Id}' is not empty. Clear it in the script first.");

        var from = task.InnerStart + tokens[branches.IfClose].EndOffset;
        var to = task.InnerStart + tokens[branches.ElseClose].EndOffset;
        return Commit(source, Splice(source, from, to, string.Empty));
    }

    /// <summary>The spaces and tabs a line starts with.</summary>
    private static string LeadingWhitespace(string script, int offset)
    {
        var start = StartOfLine(script, offset);
        var end = start;
        while (end < script.Length && script[end] is ' ' or '\t') end++;
        return script[start..end];
    }

    /// <summary>The first token of this type sitting directly in the outermost block, or -1.</summary>
    private static int IndexAtTopOfBlock(List<Token> tokens, TokenType type)
    {
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (depth == 0 && tokens[i].Type == type) return i;
            if (IsBlockOpener(tokens, i)) depth++;
            else if (IsBlockCloser(tokens, i)) depth--;
        }

        return -1;
    }

    /// <summary><c>BEGIN</c> that opens a statement block — not <c>BEGIN TRY</c> or <c>BEGIN TRANSACTION</c>.</summary>
    private static bool IsBlockOpener(List<Token> tokens, int index) =>
        tokens[index].Type == TokenType.BEGIN
        && (index + 1 >= tokens.Count
            || tokens[index + 1].Type is not (TokenType.TRY or TokenType.CATCH or TokenType.TRANSACTION or TokenType.TRAN));

    /// <summary><c>END</c> that closes a statement block — not <c>END TRY</c> or <c>END CATCH</c>.</summary>
    private static bool IsBlockCloser(List<Token> tokens, int index) =>
        tokens[index].Type == TokenType.END
        && (index + 1 >= tokens.Count || tokens[index + 1].Type is not (TokenType.TRY or TokenType.CATCH));

    /// <summary>Re-indents a relocated block to sit at <paramref name="indent"/>, keeping its shape.</summary>
    private static string Reindent(string text, string indent, string lineEnding)
    {
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        var common = lines
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Length - line.TrimStart().Length)
            .DefaultIfEmpty(0)
            .Min();

        return string.Join(
            lineEnding,
            lines.Select(line => string.IsNullOrWhiteSpace(line) ? string.Empty : indent + line[common..].TrimEnd()));
    }

    // ── Dependencies ─────────────────────────────────────────────────────────

    /// <summary>The tag a task declares its dependencies with.</summary>
    private const string AfterTag = "-- @after:";

    /// <summary>
    /// Declares that <paramref name="toId"/> runs after <paramref name="fromId"/>, on the given
    /// condition.
    ///
    /// <para>The edge is written into the script as an <c>-- @after:</c> tag above the task's label,
    /// which the lexer reads as a tag and the parser skips between statements, so the declaration
    /// costs nothing at run time and the script stays the source of truth.</para>
    ///
    /// <para>The engine runs a script top to bottom, so a declared dependency that contradicted the
    /// physical order would be a lie the canvas told about the file. Connecting therefore also moves
    /// the dependent task below the one it now waits for, when it was not already.</para>
    ///
    /// <para>A condition other than <see cref="PipelineEdgeCondition.Always"/> is not a note on the
    /// diagram: <see cref="Normalize"/> then writes the <c>BEGIN TRY</c> guard that records the
    /// upstream outcome and the <c>IF</c> that reads it, so running the file does what the canvas
    /// draws.</para>
    /// </summary>
    public PipelineEditResult Connect(
        string? script,
        string fromId,
        string toId,
        PipelineEdgeCondition condition = PipelineEdgeCondition.Always,
        string? expression = null)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        if (condition == PipelineEdgeCondition.Expression && string.IsNullOrWhiteSpace(expression))
            return PipelineEditResult.Refused(source, "A conditional edge needs the expression it runs on.");
        if (condition == PipelineEdgeCondition.Expression && UnusableExpression(expression!) is { } bad)
            return PipelineEditResult.Refused(source, bad);

        var tasks = ReadTasks(source, ast);
        var from = Find(tasks, fromId);
        var to = Find(tasks, toId);
        if (from is null) return PipelineEditResult.Refused(source, $"No task called '{fromId}'.");
        if (to is null) return PipelineEditResult.Refused(source, $"No task called '{toId}'.");
        if (string.Equals(from.Id, to.Id, StringComparison.OrdinalIgnoreCase))
            return PipelineEditResult.Refused(source, "A task cannot depend on itself.");

        var existing = to.DependsOn.FirstOrDefault(dependency =>
            string.Equals(dependency.Id, from.Id, StringComparison.OrdinalIgnoreCase));
        var declaration = new PipelineDependency(from.Id, condition, expression?.Trim());
        if (existing == declaration) return PipelineEditResult.Ok(source);

        // Order between blocks is the nesting, not a declaration: a task inside a container cannot be
        // moved past one outside it, so an edge across that boundary could never be made true.
        if (!SameScope(from, to))
            return PipelineEditResult.Refused(source, CrossScope(from, to, "ordered"));

        // Two branches of the same PARALLEL start together, so one cannot wait for the other. The
        // container says concurrency; the edge would say order. Only the script can be right.
        if (from.Container is not null
            && string.Equals(from.Container, to.Container, StringComparison.OrdinalIgnoreCase)
            && Find(tasks, from.Container)?.Kind == PipelineTaskKind.Parallel)
        {
            return PipelineEditResult.Refused(source,
                $"'{from.Id}' and '{to.Id}' are branches of '{from.Container}', so they start together. "
                + "Move one out of the PARALLEL block first.");
        }

        // A cycle cannot be executed by a linear script, and drawing one would make the canvas claim
        // something the engine can never do.
        if (existing is null && DependsOnTransitively(tasks, from.Id, to.Id))
            return PipelineEditResult.Refused(source,
                $"'{from.Id}' already waits on '{to.Id}', so this would make a cycle.");

        // Re-declaring an edge with a different condition replaces it in place rather than adding a
        // second prerequisite on the same task, which would read as "waits for all 2" of one thing.
        var declared = existing is null
            ? to.DependsOn.Append(declaration).ToList()
            : to.DependsOn.Select(dependency => dependency == existing ? declaration : dependency).ToList();

        var written = WriteDeclaration(source, to, declared);
        if (written is null) return PipelineEditResult.Refused(source, $"Could not write the dependency onto '{to.Id}'.");

        // Re-read against the rewritten script: the tag line shifts every offset below it.
        var committed = Commit(source, written);
        if (!committed.Applied) return committed;

        if (from.StartOffset > to.StartOffset)
        {
            var reordered = Move(committed.Script, to.Id, from.Id);
            if (reordered.Applied) committed = reordered;
        }

        return Normalize(source, committed.Script);
    }

    /// <summary>Removes one declared dependency, leaving the tasks and their order alone.</summary>
    public PipelineEditResult Disconnect(string? script, string fromId, string toId)
    {
        var source = script ?? string.Empty;
        if (!TryParse(source, out var ast, out var parseError))
            return PipelineEditResult.Refused(source, parseError);

        var to = Find(ReadTasks(source, ast), toId);
        if (to is null) return PipelineEditResult.Refused(source, $"No task called '{toId}'.");
        if (!to.DependsOn.Any(dependency => string.Equals(dependency.Id, fromId, StringComparison.OrdinalIgnoreCase)))
            return PipelineEditResult.Refused(source, $"'{to.Id}' does not wait on '{fromId}'.");

        var declared = to.DependsOn
            .Where(dependency => !string.Equals(dependency.Id, fromId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var written = WriteDeclaration(source, to, declared);
        if (written is null)
            return PipelineEditResult.Refused(source, $"Could not rewrite the dependencies of '{to.Id}'.");

        var committed = Commit(source, written);
        return committed.Applied ? Normalize(source, committed.Script) : committed;
    }

    /// <summary>
    /// Rewrites every declaration naming <paramref name="oldId"/> to name <paramref name="newId"/>.
    ///
    /// <para>One task per pass, reparsing between, because rewriting a tag moves every offset below
    /// it — the same reason <see cref="Normalize"/> works that way.</para>
    /// </summary>
    private string Repoint(string script, string oldId, string newId)
    {
        var current = script;
        for (var pass = 0; pass < NormalizePasses; pass++)
        {
            if (!TryParse(current, out var ast, out _)) return current;

            var stale = ReadTasks(current, ast).FirstOrDefault(task =>
                task.DependsOn.Any(dependency => string.Equals(dependency.Id, oldId, StringComparison.OrdinalIgnoreCase)));
            if (stale is null) return current;

            var declared = stale.DependsOn
                .Select(dependency => string.Equals(dependency.Id, oldId, StringComparison.OrdinalIgnoreCase)
                    ? dependency with { Id = newId }
                    : dependency)
                .ToList();

            // The gate names the old status variable, so it is rewritten with the declaration.
            var written = WriteDeclaration(current, stale with { Gate = null }, declared);
            if (written is null) return current;
            current = written;
        }

        return current;
    }

    /// <summary>True when <paramref name="taskId"/> waits on <paramref name="candidate"/>, directly or through others.</summary>
    private static bool DependsOnTransitively(IReadOnlyList<PipelineTask> tasks, string taskId, string candidate)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>([taskId]);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current)) continue;
            if (string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var dependency in Find(tasks, current)?.DependsOn ?? [])
                pending.Push(dependency.Id);
        }

        return false;
    }

    /// <summary>
    /// The reason an author's edge expression cannot be written into the script, or null.
    ///
    /// <para>It ends up inside an <c>IF</c> the canvas emits, so a fragment carrying a statement
    /// terminator or a comment opener would not stay inside it. Refusing here says so in the
    /// inspector; letting it through would produce a parse error about syntax nobody typed, or —
    /// worse — a script that parses and means something else.</para>
    /// </summary>
    private static string? UnusableExpression(string expression) =>
        expression.Contains(';', StringComparison.Ordinal) ? "An edge condition cannot contain ';'."
        : expression.Contains("--", StringComparison.Ordinal) ? "An edge condition cannot contain a comment."
        : expression.Contains("/*", StringComparison.Ordinal) ? "An edge condition cannot contain a comment."
        : expression.AsSpan().ContainsAny('\r', '\n') ? "An edge condition has to fit on one line."
        : null;

    /// <summary>
    /// Rewrites a task's declaration and the gate that enforces it, in one edit.
    ///
    /// <para>The two have to move together. A gate carrying the author's own expression is only
    /// recognisable as this service's while the declaration explaining it is still on the line above;
    /// rewrite the tag first and the <c>IF</c> becomes indistinguishable from one the author wrote,
    /// and a later pass would leave it behind, gating a task on an edge the canvas no longer draws.</para>
    ///
    /// <para>The statement is spliced before the tag because it sits below it, so the tag's offsets
    /// survive the first edit.</para>
    /// </summary>
    private static string? WriteDeclaration(string script, PipelineTask task, IReadOnlyList<PipelineDependency> declared)
    {
        var gate = GateCondition(declared);
        if (SameCondition(gate, task.Gate) || task.InnerStart < 0 || task.StatementStart < 0)
            return WriteDependencies(script, task, declared);

        var patched = Splice(
            script,
            task.StatementStart,
            task.EndOffset,
            ComposeStatement(
                script[task.InnerStart..task.InnerEnd],
                gate,
                task.Guarded ? task.Id : null,
                DetectLineEnding(script),
                LabelIndent(script, task.StartOffset)));

        return WriteDependencies(patched, task, declared);
    }

    /// <summary>
    /// Rewrites a task's <c>-- @after:</c> declaration, adding, replacing, or removing it as needed.
    ///
    /// <para>Only those lines are touched. An empty list removes the tag rather than leaving
    /// <c>-- @after:</c> behind, because a tag declaring nothing reads as a dependency the reader
    /// cannot see.</para>
    ///
    /// <para>Plain prerequisites share one line, the way they always have. An edge carrying the
    /// author's own expression gets a line to itself, because a comma inside that expression would
    /// otherwise read as the start of another prerequisite.</para>
    /// </summary>
    private static string? WriteDependencies(string script, PipelineTask task, IReadOnlyList<PipelineDependency> declared)
    {
        var lineEnding = DetectLineEnding(script);
        var indent = LabelIndent(script, task.StartOffset);
        var (tagStart, tagEnd) = DependencyTagSpan(script, task.StartOffset);

        var shared = declared.Where(dependency => dependency.Condition != PipelineEdgeCondition.Expression).ToList();
        var lines = new List<string>();
        if (shared.Count > 0) lines.Add(string.Join(", ", shared.Select(RenderDependency)));
        lines.AddRange(declared
            .Where(dependency => dependency.Condition == PipelineEdgeCondition.Expression)
            .Select(RenderDependency));

        var replacement = string.Concat(lines.Select(line => $"{indent}{AfterTag} {line}{lineEnding}"));
        return Splice(script, tagStart, tagEnd, replacement);
    }

    /// <summary>One prerequisite as the tag spells it.</summary>
    private static string RenderDependency(PipelineDependency dependency) => dependency.Condition switch
    {
        PipelineEdgeCondition.OnSuccess => $"{dependency.Id} on success",
        PipelineEdgeCondition.OnFailure => $"{dependency.Id} on failure",
        PipelineEdgeCondition.OnCompletion => $"{dependency.Id} on completion",
        PipelineEdgeCondition.Expression => $"{dependency.Id} when {dependency.Expression}",
        _ => dependency.Id,
    };

    /// <summary>
    /// The span of the task's existing <c>-- @after:</c> declaration, or an empty span where one
    /// would go.
    ///
    /// <para>Only the run of tag lines immediately above the label counts. A tag further up belongs
    /// to whatever sits between them, and claiming it would attach one task's dependencies to
    /// another.</para>
    /// </summary>
    private static (int Start, int End) DependencyTagSpan(string script, int labelStart)
    {
        var lineStart = StartOfLine(script, labelStart);
        var start = lineStart;
        while (start > 0)
        {
            var previousStart = StartOfLine(script, start - 1);
            if (!script[previousStart..start].TrimStart().StartsWith(AfterTag, StringComparison.OrdinalIgnoreCase))
                break;
            start = previousStart;
        }

        return (start, lineStart);
    }

    /// <summary>
    /// The prerequisites a task declares, in the order the author wrote them.
    ///
    /// <para>A name the grammar cannot use as a label is dropped rather than carried as a dependency
    /// on nothing — the author is mid-edit, and a half-typed name is not an edge.</para>
    /// </summary>
    private static List<PipelineDependency> ReadDependencies(string script, int labelStart)
    {
        var (start, end) = DependencyTagSpan(script, labelStart);
        if (end <= start) return [];

        var declared = new List<PipelineDependency>();
        foreach (var raw in script[start..end].Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(AfterTag, StringComparison.OrdinalIgnoreCase)) continue;
            var body = line[AfterTag.Length..].Trim();
            if (body.Length == 0) continue;

            // An expression owns the rest of its line: splitting it on commas would cut a function
            // call in half and turn the tail into a prerequisite the script never declared.
            var when = body.IndexOf(" when ", StringComparison.OrdinalIgnoreCase);
            if (when >= 0)
            {
                var id = body[..when].Trim();
                var expression = body[(when + " when ".Length)..].Trim();
                if (IsValidTaskId(id) && expression.Length > 0)
                    declared.Add(new PipelineDependency(id, PipelineEdgeCondition.Expression, expression));
                continue;
            }

            foreach (var item in body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (id, condition) = SplitCondition(item);
                if (IsValidTaskId(id)) declared.Add(new PipelineDependency(id, condition));
            }
        }

        return declared;
    }

    /// <summary>Splits <c>name on success</c> into its name and its condition.</summary>
    private static (string Id, PipelineEdgeCondition Condition) SplitCondition(string item)
    {
        foreach (var (suffix, condition) in TagSuffixes)
        {
            if (item.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return (item[..^suffix.Length].Trim(), condition);
        }

        return (item, PipelineEdgeCondition.Always);
    }

    private static readonly (string Suffix, PipelineEdgeCondition Condition)[] TagSuffixes =
    [
        (" on success", PipelineEdgeCondition.OnSuccess),
        (" on failure", PipelineEdgeCondition.OnFailure),
        (" on completion", PipelineEdgeCondition.OnCompletion),
    ];

    // ── Guards and gates ─────────────────────────────────────────────────────

    /// <summary>The variable a guarded task records its outcome in: 0 not run, 1 succeeded, -1 threw.</summary>
    private static string StatusName(string id) => $"{id}_status";

    private static string StatusVariable(string id) => $"@{StatusName(id)}";

    private static string StatusDeclaration(string id) => $"DECLARE {StatusVariable(id)} INT = 0;";

    /// <summary>
    /// The <c>IF</c> condition a task's declared edges add up to, or null when it needs no gate.
    ///
    /// <para>Several conditions on one task are a join, exactly as several plain prerequisites are:
    /// every one of them has to hold. <see cref="PipelineEdgeCondition.OnCompletion"/> contributes
    /// no term — it says the dependent runs either way, and what it really asks for is the guard on
    /// the task it waits for, so a failure there stops aborting the run.</para>
    /// </summary>
    private static string? GateCondition(IReadOnlyList<PipelineDependency> dependencies)
    {
        var terms = new List<string>();
        foreach (var dependency in dependencies)
        {
            switch (dependency.Condition)
            {
                case PipelineEdgeCondition.OnSuccess:
                    terms.Add($"{StatusVariable(dependency.Id)} = 1");
                    break;
                case PipelineEdgeCondition.OnFailure:
                    terms.Add($"{StatusVariable(dependency.Id)} = -1");
                    break;
                case PipelineEdgeCondition.Expression when !string.IsNullOrWhiteSpace(dependency.Expression):
                    terms.Add($"({dependency.Expression.Trim()})");
                    break;
                default:
                    break;
            }
        }

        return terms.Count == 0 ? null : string.Join(" AND ", terms);
    }

    /// <summary>True when some other task's edge needs this one to report how it finished.</summary>
    private static bool NeedsGuard(IReadOnlyList<PipelineTask> tasks, string id) =>
        tasks.SelectMany(task => task.DependsOn).Any(dependency =>
            dependency.Condition is PipelineEdgeCondition.OnSuccess
                or PipelineEdgeCondition.OnFailure
                or PipelineEdgeCondition.OnCompletion
            && string.Equals(dependency.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Brings the script's control flow back in line with what its tags declare.
    ///
    /// <para>The tag is the declaration; the <c>BEGIN TRY</c> guard and the <c>IF</c> gate are how
    /// the engine obeys it. Writing them from the declaration — rather than alongside it — is what
    /// keeps the two from drifting: a hand-edited tag produces the control flow it describes on the
    /// next canvas edit, and an edge that was removed takes its wrapper with it.</para>
    ///
    /// <para>One task per pass, reparsing between, because every rewrite moves every offset below
    /// it. Scripts are small and edits are one at a time; a clever incremental version of this would
    /// buy nothing and would be the thing that corrupts a file.</para>
    /// </summary>
    private PipelineEditResult Normalize(string original, string script)
    {
        var current = script;
        for (var pass = 0; pass < NormalizePasses; pass++)
        {
            if (!TryParse(current, out var ast, out var parseError))
                return PipelineEditResult.Refused(original, $"The edit would not parse: {parseError}");

            var tasks = ReadTasks(current, ast);
            var next = NextNormalization(current, tasks);
            if (next is null) return PipelineEditResult.Ok(current);

            current = next;
        }

        return PipelineEditResult.Refused(original, "The pipeline's control flow could not be settled.");
    }

    /// <summary>How many rewrites one normalisation may take before it is treated as not converging.</summary>
    private const int NormalizePasses = 128;

    /// <summary>The script with the first out-of-date wrapper rewritten, or null when none is.</summary>
    private static string? NextNormalization(string script, IReadOnlyList<PipelineTask> tasks)
    {
        var lineEnding = DetectLineEnding(script);
        var known = tasks.Select(task => task.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var task in tasks)
        {
            // A conditional edge onto a task that is no longer in the script would gate on a
            // variable nothing declares. The declaration goes; a plain prerequisite naming a missing
            // task is left alone, because that one is only ever a stale line, never a broken run.
            var live = task.DependsOn
                .Where(dependency => dependency.Condition == PipelineEdgeCondition.Always || known.Contains(dependency.Id))
                .ToList();
            if (live.Count != task.DependsOn.Count)
                return WriteDependencies(script, task, live);

            var gate = GateCondition(task.DependsOn);
            var guard = NeedsGuard(tasks, task.Id);
            if (guard == task.Guarded && SameCondition(gate, task.Gate)) continue;

            if (task.InnerStart < 0 || task.StatementStart < 0) continue;

            var rewritten = Splice(
                script,
                task.StatementStart,
                task.EndOffset,
                ComposeStatement(
                    script[task.InnerStart..task.InnerEnd],
                    gate,
                    guard ? task.Id : null,
                    lineEnding,
                    LabelIndent(script, task.StartOffset)));

            return WriteStatusDeclaration(rewritten, task, guard, lineEnding);
        }

        return null;
    }

    /// <summary>
    /// The task's statement wrapped in the control flow its edges call for.
    ///
    /// <para>The guard is outside the gate on purpose. A task whose gate is false never ran, so its
    /// status stays at the 0 it was declared with — neither success nor failure — and a downstream
    /// <c>on failure</c> edge does not fire for a task that was skipped.</para>
    /// </summary>
    /// <param name="indent">
    /// The whitespace the task's label sits behind, for a task inside a container. The composed
    /// statement's first line is spliced in after that indentation and so carries none of its own;
    /// every line under it is shifted to match, which is what keeps a nested guard readable.
    /// </param>
    private static string ComposeStatement(string inner, string? gate, string? guardId, string lineEnding, string indent = "")
    {
        var text = Dedent(inner, lineEnding);

        if (gate is not null)
            text = $"IF {gate}{lineEnding}BEGIN{lineEnding}{Indent(text, lineEnding)}{lineEnding}END;";

        if (guardId is not null)
        {
            text = $"BEGIN TRY{lineEnding}{Indent(text, lineEnding)}{lineEnding}"
                + $"    SET {StatusVariable(guardId)} = 1;{lineEnding}"
                + $"END TRY{lineEnding}BEGIN CATCH{lineEnding}"
                + $"    SET {StatusVariable(guardId)} = -1;{lineEnding}"
                + $"    PRINT 'Task {guardId} failed: ' + ERROR_MESSAGE();{lineEnding}"
                + "END CATCH;";
        }

        // Applied once, at the end: the wrappers are composed at column zero so a gate inside a
        // guard is not indented twice.
        if (indent.Length == 0) return text;
        return string.Join(
            lineEnding,
            text.Split(lineEnding).Select((line, index) =>
                index == 0 || string.IsNullOrWhiteSpace(line) ? line : indent + line));
    }

    /// <summary>
    /// Removes the indentation a wrapper added, so wrapping and unwrapping are inverses.
    ///
    /// <para>The statement's own first line starts at its offset and carries no leading whitespace,
    /// so the block it belongs to is measured from the lines under it. Without this, every gate an
    /// author adds and removes walks the body four more spaces to the right.</para>
    /// </summary>
    private static string Dedent(string text, string lineEnding)
    {
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
        if (lines.Count < 2) return text.Trim();

        var common = lines.Skip(1)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Length - line.TrimStart().Length)
            .DefaultIfEmpty(0)
            .Min();

        return string.Join(
            lineEnding,
            lines.Select((line, index) => index == 0 || string.IsNullOrWhiteSpace(line) ? line.Trim() : line[common..].TrimEnd()));
    }

    private static string Indent(string text, string lineEnding) =>
        string.Join(lineEnding, text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => string.IsNullOrWhiteSpace(line) ? string.Empty : "    " + line.TrimEnd()));

    /// <summary>Adds or removes the <c>DECLARE</c> that gives a guarded task somewhere to report to.</summary>
    private static string WriteStatusDeclaration(string script, PipelineTask task, bool guarded, string lineEnding)
    {
        var (start, end) = StatusDeclarationSpan(script, task);
        if (guarded == end > start) return script;

        var indent = LabelIndent(script, task.StartOffset);
        return Splice(script, start, end, guarded ? $"{indent}{StatusDeclaration(task.Id)}{lineEnding}" : string.Empty);
    }

    /// <summary>
    /// The span of a guarded task's status <c>DECLARE</c>, or an empty span where one would go.
    ///
    /// <para>It sits directly above the task's own declaration, so it travels with the task and is
    /// removed with it, rather than being left behind naming something the script no longer has.</para>
    /// </summary>
    private static (int Start, int End) StatusDeclarationSpan(string script, PipelineTask task)
    {
        var (tagStart, _) = DependencyTagSpan(script, task.StartOffset);
        if (tagStart == 0) return (tagStart, tagStart);

        var previousStart = StartOfLine(script, tagStart - 1);
        return string.Equals(script[previousStart..tagStart].Trim(), StatusDeclaration(task.Id), StringComparison.OrdinalIgnoreCase)
            ? (previousStart, tagStart)
            : (tagStart, tagStart);
    }

    /// <summary>The whitespace a task's label sits behind, so a written tag lines up with it.</summary>
    private static string LabelIndent(string script, int labelStart)
    {
        var lineStart = StartOfLine(script, labelStart);
        return script[lineStart..labelStart];
    }

    private static int StartOfLine(string script, int offset)
    {
        var start = Math.Clamp(offset, 0, script.Length);
        while (start > 0 && script[start - 1] != '\n') start--;
        return start;
    }

    // ── Reading ──────────────────────────────────────────────────────────────

    internal static IReadOnlyList<PipelineTask> ReadTasks(string script, Script ast)
    {
        var tasks = new List<PipelineTask>();
        ReadInto(script, ast.Statements, container: null, tasks);
        return tasks;
    }

    /// <summary>
    /// Reads the tasks in one list of statements, then the tasks inside any container among them.
    ///
    /// <para>Only a <em>labelled</em> container opens a scope. An unlabelled block has no identity
    /// to name as a parent, and reporting its children as top-level tasks would have the canvas
    /// offering to reorder them against statements they cannot legally move past.</para>
    /// </summary>
    private static void ReadInto(string script, IReadOnlyList<Statement> statements, string? container, List<PipelineTask> tasks)
    {
        for (var i = 0; i < statements.Count - 1; i++)
        {
            if (statements[i] is not SectionLabelStatement label) continue;

            var outer = statements[i + 1];
            var start = label.StartOffset;
            var end = outer.EndOffset;
            if (start < 0 || end <= start || end > script.Length) continue;

            var dependencies = ReadDependencies(script, start);

            // The guard and the gate are wrappers this service writes; the task is what sits inside
            // them. Unwrapping is deliberately conservative — a hand-authored TRY/CATCH or IF that
            // does not carry the bookkeeping the canvas writes is left as an ordinary read-only
            // projection stage rather than quietly adopted and then rewritten by a normalisation.
            var inner = Unwrap(script, label.LabelName, outer, dependencies, out var guarded, out var gate);
            if (KindOf(inner) is not { } kind) continue;
            if (inner.StartOffset < start || inner.EndOffset > end || inner.EndOffset <= inner.StartOffset) continue;

            // Only an execution task has a connection and a block body to read back. The others are
            // reported as a task — addressable, movable, deletable — with their statement text as the
            // body, because the canvas has no field editor for their parts yet, and inventing empty
            // fields would read as "this task has no recipient" rather than "not shown here".
            var slice = script[start..end];
            if (kind == PipelineTaskKind.Execution)
            {
                var spans = TokenSpans(slice, start);
                if (spans is null) continue;

                tasks.Add(new PipelineTask(
                    label.LabelName,
                    kind,
                    script[spans.Value.ConnectionStart..spans.Value.ConnectionEnd],
                    script[spans.Value.BodyStart..spans.Value.BodyEnd].Trim('\r', '\n'),
                    label.Line,
                    start,
                    end,
                    dependencies,
                    guarded,
                    gate,
                    outer.StartOffset,
                    inner.StartOffset,
                    inner.EndOffset,
                    container,
                    EndLine: LastLine(script, label.Line, start, end)));
                continue;
            }

            var loop = kind == PipelineTaskKind.Foreach ? LoopHeader(script, inner) : (null, null);
            var elseBody = OwnedElse(inner);

            var read = new PipelineTask(
                label.LabelName,
                kind,
                string.Empty,
                kind.IsContainer() ? string.Empty : script[inner.StartOffset..inner.EndOffset].Trim(),
                label.Line,
                start,
                end,
                dependencies,
                guarded,
                gate,
                outer.StartOffset,
                inner.StartOffset,
                inner.EndOffset,
                container,
                loop.Item1,
                loop.Item2,
                LastLine(script, label.Line, start, end),
                HasElse: elseBody is not null);

            // The fields the editor may offer are the ones found as exact spans in this statement,
            // with the values they hold now. A field not in here is edited in the script.
            tasks.Add(read with { Fields = kind == PipelineTaskKind.Foreach ? LoopFields(read) : OfferedFields(script, read) });

            if (kind.IsContainer() && ChildStatements(inner) is { } children)
                ReadInto(script, children, label.LabelName, tasks);
            if (elseBody is not null)
                ReadInto(script, elseBody.Statements, ElseScope(label.LabelName), tasks);
        }
    }

    /// <summary>
    /// An IF's ELSE body, when it is one the canvas can name: a <c>BEGIN … END</c> block, with no
    /// <c>ELSE IF</c> chain before it. A chain has more branches than one name each can address, so
    /// it stays the author's and its statements stay read-only stages.
    /// </summary>
    internal static BlockStatement? OwnedElse(Statement statement) =>
        statement is IfStatement { ElseBody: BlockStatement body } branch && (branch.ElseIfClauses?.Count ?? 0) == 0
            ? body
            : null;

    /// <summary>
    /// The last line a task occupies, counted from the line its label sits on.
    ///
    /// <para>Counted within the task's own span rather than from the top of the file, so reading a
    /// script of any size costs what the tasks cost. It is what lets the editor reveal and highlight
    /// exactly the lines an Add wrote, which is the whole point of writing them there.</para>
    /// </summary>
    private static int LastLine(string script, int firstLine, int start, int end)
    {
        var line = firstLine;
        for (var i = start; i < end; i++)
        {
            if (script[i] == '\n') line++;
        }

        return line;
    }

    /// <summary>The statements a container holds, in the order the engine runs them.</summary>
    private static IReadOnlyList<Statement>? ChildStatements(Statement container) => container switch
    {
        ParallelStatement parallel => parallel.Body.Statements,
        ForeachStatement loop when loop.Body is BlockStatement block => block.Statements,
        ForStatement loop when loop.Body is BlockStatement block => block.Statements,
        WhileStatement loop when loop.Body is BlockStatement block => block.Statements,
        TryCatchStatement scope when scope.TryBody is BlockStatement block => block.Statements,

        // The IF body. Its ELSE is read separately, under its own name — see OwnedElse.
        IfStatement branch when branch.IfBody is BlockStatement block => block.Statements,
        _ => null,
    };

    /// <summary>
    /// A loop's variable and the collection it walks, read back from the source between
    /// <c>FOREACH</c> and the <c>BEGIN</c> that opens its body.
    ///
    /// <para>Read from the tokens rather than the AST because the parser records no offsets for the
    /// collection expression, and the serializer rewrites it — a <c>#temp</c> and a subquery both
    /// have to come back exactly as the author typed them.</para>
    /// </summary>
    private static (string? Variable, string? Collection) LoopHeader(string script, Statement loop)
    {
        if (LoopHeaderSpans(script, loop.StartOffset, loop.EndOffset) is not { } spans) return (null, null);
        return (
            script[spans.VariableStart..spans.VariableEnd].Trim(),
            script[spans.CollectionStart..spans.CollectionEnd].Trim());
    }

    private readonly record struct LoopSpans(
        int VariableStart, int VariableEnd,
        int CollectionStart, int CollectionEnd);

    private static LoopSpans? LoopHeaderSpans(string script, int start, int end)
    {
        if (start < 0 || end <= start || end > script.Length) return null;

        List<Token> tokens;
        try
        {
            tokens = new Lexer(script[start..end]).Tokenize();
        }
        catch
        {
            return null;
        }

        var inIndex = tokens.FindIndex(token => token.Type == TokenType.IN);
        var beginIndex = tokens.FindIndex(token => token.Type == TokenType.BEGIN);
        if (inIndex < 2 || beginIndex <= inIndex + 1) return null;

        return new LoopSpans(
            start + tokens[1].Offset, start + tokens[inIndex - 1].EndOffset,
            start + tokens[inIndex + 1].Offset, start + tokens[beginIndex].Offset);
    }

    /// <summary>
    /// Looks through the wrappers a conditional edge writes and reports the statement inside.
    ///
    /// <para>A <c>BEGIN TRY</c> is only this service's guard when its body records the task's outcome
    /// into <c>@&lt;label&gt;_status</c>. An <c>IF</c> is only this service's gate when it reads
    /// nothing but those status variables, or when it says exactly what the task's own declared
    /// conditions say. Anything else is the author's own control flow: it is left intact, and the
    /// task stays outside the editable set rather than being adopted and then rewritten.</para>
    /// </summary>
    private static Statement Unwrap(
        string script,
        string id,
        Statement outer,
        IReadOnlyList<PipelineDependency> dependencies,
        out bool guarded,
        out string? gate)
    {
        guarded = false;
        gate = null;

        var current = outer;
        if (current is TryCatchStatement candidate
            && RecordsStatus(candidate.TryBody, id)
            && Single(candidate.TryBody) is { } inside)
        {
            guarded = true;
            current = inside;
        }

        if (current is IfStatement conditional
            && conditional.ElseBody is null
            && (conditional.ElseIfClauses?.Count ?? 0) == 0
            && Single(conditional.IfBody) is { } gated
            && GateText(script, outer) is { } text
            && IsCanvasGate(text, dependencies))
        {
            gate = text;
            current = gated;
        }

        return current;
    }

    /// <summary>The one statement a wrapper body holds, ignoring the bookkeeping the canvas writes.</summary>
    private static Statement? Single(Statement body)
    {
        var statements = body is BlockStatement block ? block.Statements : [body];
        var real = statements.Where(statement => statement is not SetVariableStatement and not PrintStatement).ToList();
        return real.Count == 1 ? real[0] : null;
    }

    /// <summary>True when this TRY body records the task's outcome, which is what makes it a guard.</summary>
    private static bool RecordsStatus(Statement body, string id)
    {
        var statements = body is BlockStatement block ? block.Statements : [body];
        return statements.OfType<SetVariableStatement>()
            .Any(set => string.Equals(set.VariableName.TrimStart('@'), StatusName(id), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The condition source text of a task's gate, read back by re-lexing the task's own slice.
    ///
    /// <para>The parser records no offsets for expressions, and the serializer reformats them —
    /// <c>-1</c> comes back as <c>(0 - 1)</c> — so neither can answer whether the gate on disk is
    /// still the one the canvas wrote. The tokens can.</para>
    /// </summary>
    private static string? GateText(string script, Statement outer)
    {
        var start = outer.StartOffset;
        var end = outer.EndOffset;
        if (start < 0 || end <= start || end > script.Length) return null;

        List<Token> tokens;
        try
        {
            tokens = new Lexer(script[start..end]).Tokenize();
        }
        catch
        {
            return null;
        }

        var index = 0;
        if (index + 1 < tokens.Count && tokens[index].Type == TokenType.BEGIN && tokens[index + 1].Type == TokenType.TRY)
            index += 2;
        if (index >= tokens.Count || tokens[index].Type != TokenType.IF) return null;

        var conditionStart = index + 1;
        if (conditionStart >= tokens.Count) return null;

        // An expression never contains a bare BEGIN, so the first one closes the condition.
        var body = tokens.FindIndex(conditionStart, token => token.Type == TokenType.BEGIN);
        if (body < 0) return null;

        var text = script[(start + tokens[conditionStart].Offset)..(start + tokens[body].Offset)].Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// True when this <c>IF</c> is one the canvas wrote, and so is safe to rewrite or remove.
    ///
    /// <para>Every conjunct has to be accounted for: either it reads a task status variable — a name
    /// this service owns — or it is a condition the task still declares. A gate one edge out of date
    /// still qualifies, which is what lets an edge be removed without stranding the <c>IF</c> that
    /// enforced it. A condition with a term belonging to neither is the author's, and is left
    /// alone.</para>
    /// </summary>
    private static bool IsCanvasGate(string condition, IReadOnlyList<PipelineDependency> dependencies)
    {
        var declared = dependencies
            .Where(dependency => dependency.Condition == PipelineEdgeCondition.Expression)
            .Select(dependency => Collapse($"({dependency.Expression})"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var terms = condition.Split(" AND ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return terms.Length > 0
            && terms.All(term => StatusTerm().IsMatch(term) || declared.Contains(Collapse(term)));
    }

    [GeneratedRegex(@"^@[A-Za-z_][A-Za-z0-9_]*_status\s*=\s*-?1$", RegexOptions.IgnoreCase)]
    private static partial Regex StatusTerm();

    /// <summary>Compares two conditions the way the script means them: whitespace is not content.</summary>
    private static bool SameCondition(string? left, string? right) =>
        string.Equals(Collapse(left), Collapse(right), StringComparison.OrdinalIgnoreCase);

    private static string Collapse(string? text) =>
        new((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>The kind a labelled statement represents, or null when the canvas does not model it.</summary>
    private static PipelineTaskKind? KindOf(Statement statement) => statement switch
    {
        ExecutePushdownStatement => PipelineTaskKind.Execution,
        AssertStatement => PipelineTaskKind.Validation,
        EmailStatement => PipelineTaskKind.Notification,
        ParallelStatement => PipelineTaskKind.Parallel,
        ForeachStatement => PipelineTaskKind.Foreach,

        // A file or directory statement is read back as the verb it was written with, so the card
        // says MOVE where the script says MOVE. The compression and encryption verbs share these
        // statement types and are deliberately not modelled: they carry passphrases and key files
        // the canvas has no field for, so they stay read-only projection stages.
        FileOperationStatement file => file.Type switch
        {
            FileOpType.Copy => PipelineTaskKind.CopyFile,
            FileOpType.Move => PipelineTaskKind.MoveFile,
            FileOpType.Rename => PipelineTaskKind.RenameFile,
            FileOpType.Delete => PipelineTaskKind.DeleteFile,
            _ => null,
        },
        DirectoryOperationStatement directory => directory.Type switch
        {
            DirectoryOpType.Create => PipelineTaskKind.CreateDirectory,
            DirectoryOpType.Delete => PipelineTaskKind.DeleteDirectory,
            DirectoryOpType.DeleteContents => PipelineTaskKind.DeleteDirectoryContents,
            DirectoryOpType.Rename => PipelineTaskKind.RenameDirectory,
            DirectoryOpType.Move => PipelineTaskKind.MoveDirectory,
            DirectoryOpType.Copy => PipelineTaskKind.CopyDirectory,
            _ => null,
        },

        IfStatement => PipelineTaskKind.If,
        ForStatement => PipelineTaskKind.For,
        WhileStatement => PipelineTaskKind.While,
        ThrowStatement => PipelineTaskKind.Throw,
        BreakStatement => PipelineTaskKind.Break,
        ContinueStatement => PipelineTaskKind.Continue,
        WaitForStatement => PipelineTaskKind.WaitFor,
        // A SELECT INTO reading a connection's table is an extract; one reading a #temp is a transform,
        // named for what it does to it.
        SelectStatement { IntoTable: not null } select when !ReadsATempTable(select) => PipelineTaskKind.Extract,
        SelectStatement { IntoTable: not null, Joins.Count: > 0 } => PipelineTaskKind.Join,
        SelectStatement { IntoTable: not null, GroupBy.Count: > 0 } => PipelineTaskKind.Summarise,
        SelectStatement { IntoTable: not null } => PipelineTaskKind.Reshape,
        InsertStatement => PipelineTaskKind.Load,
        MergeStatement => PipelineTaskKind.Upsert,
        ExpectSchemaStatement => PipelineTaskKind.ExpectSchema,
        DropTableStatement drop when drop.TargetTable.TableName.StartsWith('#') => PipelineTaskKind.DropTemp,
        // A TRY/CATCH that opens a transaction is a scope; one that does not is the author's own
        // error handling, and the canvas has nothing to say about it.
        TryCatchStatement scope when OpensATransaction(scope) => PipelineTaskKind.Transaction,
        _ => null,
    };

    private static bool ReadsATempTable(SelectStatement select) =>
        select.FromTable?.TableName?.StartsWith('#') == true;

    private static bool OpensATransaction(TryCatchStatement scope) =>
        scope.TryBody is BlockStatement { Statements: [BeginTransactionStatement, ..] };

    /// <summary>
    /// Whether a task dropped beside <paramref name="sibling"/> would land inside a loop.
    ///
    /// <para>Walks the containers outwards, because a loop three blocks up is still the loop a
    /// <c>BREAK</c> leaves. Only containers the canvas reads are on that chain — a hand-written
    /// unlabelled loop is not a task, so this answers no and the edit is refused rather than
    /// written on a guess.</para>
    /// </summary>
    private static bool InALoop(IReadOnlyList<PipelineTask> tasks, PipelineTask sibling)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var container = FindContainer(tasks, sibling.Container); container is not null; container = FindContainer(tasks, container.Container))
        {
            if (container.Kind.IsLoop()) return true;
            if (!seen.Add(container.Id)) return false; // A cycle cannot happen in a parsed script; not looping forever if it does.
        }

        return false;
    }

    private static string OnlyInALoop(PipelineTaskKind kind, string? siblingId) =>
        siblingId is null
            ? $"{kind.ToString().ToUpperInvariant()} only means something inside a loop. Drop it into a FOR, FOREACH, or WHILE block."
            : $"{kind.ToString().ToUpperInvariant()} only means something inside a loop, and '{siblingId}' is not in one. "
              + "Drop it into a FOR, FOREACH, or WHILE block.";

    internal static PipelineTask? Find(IReadOnlyList<PipelineTask> tasks, string? id) =>
        id is null ? null : tasks.FirstOrDefault(task => string.Equals(task.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every label a <c>GOTO</c> anywhere in the script jumps to.
    ///
    /// <para>Walks into control-flow bodies, not just plain blocks: a jump inside an <c>IF</c> is the
    /// normal way one is written, and a rename that only checked the top level would happily break
    /// it. The parse gate would still refuse the result, but "the edit would not parse" is a much
    /// worse answer than "that label is a GOTO target".</para>
    /// </summary>
    private static HashSet<string> GotoTargets(Script ast)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(ast.Statements);
        return targets;

        void Walk(IEnumerable<Statement> statements)
        {
            foreach (var statement in statements)
            {
                if (statement is GotoStatement jump) targets.Add(jump.LabelName);
                foreach (var body in Bodies(statement))
                    Walk(body);
            }
        }
    }

    private static IEnumerable<IEnumerable<Statement>> Bodies(Statement statement)
    {
        switch (statement)
        {
            case BlockStatement block: yield return block.Statements; break;
            case ParallelStatement parallel: yield return parallel.Body.Statements; break;
            case IfStatement conditional:
                yield return [conditional.IfBody];
                foreach (var clause in conditional.ElseIfClauses ?? [])
                    yield return [clause.Body];
                if (conditional.ElseBody is not null) yield return [conditional.ElseBody];
                break;
            case TryCatchStatement tryCatch:
                yield return [tryCatch.TryBody];
                yield return [tryCatch.CatchBody];
                break;
            case WhileStatement loop: yield return [loop.Body]; break;
            case ForStatement loop: yield return [loop.Body]; break;
            case ForeachStatement loop: yield return [loop.Body]; break;
            case ParallelForStatement loop: yield return [loop.Body]; break;
        }
    }

    /// <summary>
    /// The offsets of the three editable runs inside a task's own text: the label name, the
    /// connection alias, and the block body between its matching <c>BEGIN</c> and <c>END</c>.
    ///
    /// <para>Found by re-lexing the task's slice rather than by scanning for keywords, so a body that
    /// contains the word BEGIN inside a string or a comment cannot be mistaken for the block's own,
    /// and nested BEGIN/END pairs in the pushed-down SQL are counted rather than tripped over.</para>
    /// </summary>
    private static TaskSpans? TokenSpans(string slice, int origin)
    {
        List<Token> tokens;
        try
        {
            tokens = new Lexer(slice).Tokenize();
        }
        catch
        {
            return null;
        }

        if (tokens.Count < 2 || tokens[1].Type != TokenType.COLON) return null;
        var label = tokens[0];

        var executeIndex = tokens.FindIndex(2, token => token.Type is TokenType.EXECUTE or TokenType.EXEC);
        if (executeIndex < 0 || executeIndex + 1 >= tokens.Count) return null;
        var connection = tokens[executeIndex + 1];

        var beginIndex = tokens.FindIndex(executeIndex, token => token.Type == TokenType.BEGIN);
        if (beginIndex < 0) return null;

        var depth = 0;
        var endIndex = -1;
        for (var i = beginIndex; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.BEGIN) depth++;
            else if (tokens[i].Type == TokenType.END && --depth == 0) { endIndex = i; break; }
        }
        if (endIndex < 0) return null;

        return new TaskSpans(
            origin + label.Offset, origin + label.EndOffset,
            origin + connection.Offset, origin + connection.EndOffset,
            origin + tokens[beginIndex].EndOffset, origin + tokens[endIndex].Offset);
    }

    private readonly record struct TaskSpans(
        int LabelStart, int LabelEnd,
        int ConnectionStart, int ConnectionEnd,
        int BodyStart, int BodyEnd);

    // ── Writing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The statement a task of this kind becomes.
    ///
    /// <para>Every literal goes through <see cref="Literal"/>, so a path or a message containing a
    /// quote is escaped rather than closing the string early and rewriting the rest of the script as
    /// something else entirely. The emitted forms are covered one per kind by focused parse, lint,
    /// formatter, and reference tests — that gate is why the palette offers them at all.</para>
    /// </summary>
    private static string RenderTask(PipelineTaskDraft draft, string lineEnding) => draft.Kind switch
    {
        PipelineTaskKind.Execution =>
            $"{draft.Id}:{lineEnding}EXECUTE {draft.Connection} BEGIN{RenderBody(draft.Body, lineEnding)}END;",

        // File and directory work. Every one of these is one verb over one or two paths, so they
        // share a renderer rather than repeating the same escape and the same label ten times.
        PipelineTaskKind.CopyFile => Path2(draft, "COPY FILE", lineEnding),
        PipelineTaskKind.MoveFile => Path2(draft, "MOVE FILE", lineEnding),
        PipelineTaskKind.RenameFile => Path2(draft, "RENAME FILE", lineEnding),
        PipelineTaskKind.DeleteFile => Path1(draft, "DELETE FILE", lineEnding),
        PipelineTaskKind.CreateDirectory => Path1(draft, "CREATE DIRECTORY", lineEnding),
        PipelineTaskKind.DeleteDirectory => Path1(draft, "DELETE DIRECTORY", lineEnding),
        PipelineTaskKind.DeleteDirectoryContents => Path1(draft, "DELETE DIRECTORY CONTENTS", lineEnding),
        PipelineTaskKind.RenameDirectory => Path2(draft, "RENAME DIRECTORY", lineEnding),
        PipelineTaskKind.MoveDirectory => Path2(draft, "MOVE DIRECTORY", lineEnding),
        PipelineTaskKind.CopyDirectory => Path2(draft, "COPY DIRECTORY", lineEnding),

        PipelineTaskKind.Validation =>
            $"{draft.Id}:{lineEnding}ASSERT {draft.Condition},{lineEnding}    {Literal(draft.Message)};",

        // The connection may have no DEFAULT_FROM, so the sender is a field the author fills in
        // rather than something this quietly omits.
        PipelineTaskKind.Notification =>
            $"{draft.Id}:{lineEnding}SEND EMAIL{lineEnding}"
            + $"    TO {Literal(draft.Recipient)}{lineEnding}"
            + $"    FROM {Literal(draft.Sender)}{lineEnding}"
            + $"    SUBJECT {Literal(draft.Subject)}{lineEnding}"
            + $"    BODY {Literal(draft.Body)}{lineEnding}"
            + $"    AT {draft.Connection};",

        // A container is created empty and filled by dragging tasks into it. Every one of these
        // shapes parses with an empty body, so there is no placeholder statement to write and then
        // explain away — and no moment where the canvas has put something in the file the author did
        // not ask for.
        PipelineTaskKind.Parallel =>
            $"{draft.Id}:{lineEnding}PARALLEL BEGIN{lineEnding}END;",

        PipelineTaskKind.Foreach =>
            $"{draft.Id}:{lineEnding}FOREACH @{(draft.Variable ?? string.Empty).TrimStart('@')} IN {draft.Collection?.Trim()}"
            + $"{lineEnding}BEGIN{lineEnding}END;",

        // The documented rollback handler, not a bare BEGIN TRANSACTION: a scope that committed on
        // the way out but left a half-written transaction open on the way in would be worse than no
        // scope at all.
        PipelineTaskKind.Transaction =>
            $"{draft.Id}:{lineEnding}BEGIN TRY{lineEnding}"
            + $"    BEGIN TRANSACTION;{lineEnding}"
            + $"    COMMIT;{lineEnding}"
            + $"END TRY{lineEnding}BEGIN CATCH{lineEnding}"
            + $"    IF @@TRANCOUNT > 0 ROLLBACK;{lineEnding}"
            + $"    THROW;{lineEnding}"
            + "END CATCH;",

        // Control flow. The containers are written empty for the same reason PARALLEL is: the author
        // fills them by dragging tasks in, and a placeholder statement would be something the canvas
        // put in the file that nobody asked for.
        PipelineTaskKind.If =>
            $"{draft.Id}:{lineEnding}IF {draft.Condition?.Trim()}{lineEnding}BEGIN{lineEnding}END;",

        PipelineTaskKind.While =>
            $"{draft.Id}:{lineEnding}WHILE {draft.Condition?.Trim()}{lineEnding}BEGIN{lineEnding}END;",

        PipelineTaskKind.For =>
            $"{draft.Id}:{lineEnding}FOR @{(draft.Variable ?? string.Empty).TrimStart('@')} "
            + $"= {draft.Start?.Trim()} TO {draft.End?.Trim()}"
            + (string.IsNullOrWhiteSpace(draft.Step) ? string.Empty : $" STEP {draft.Step.Trim()}")
            + $"{lineEnding}BEGIN{lineEnding}END;",

        PipelineTaskKind.Throw =>
            $"{draft.Id}:{lineEnding}THROW {Literal(draft.Message)};",

        PipelineTaskKind.Break => $"{draft.Id}:{lineEnding}BREAK;",

        PipelineTaskKind.Continue => $"{draft.Id}:{lineEnding}CONTINUE;",

        PipelineTaskKind.WaitFor =>
            $"{draft.Id}:{lineEnding}WAITFOR {(draft.Until ? "TIME" : "DELAY")} {Literal(draft.Delay?.Trim())};",

        // ── Moving data ──────────────────────────────────────────────────────
        // Written one clause per line, the way the reference pages write them, because this is the
        // text the author learns the statement from.
        PipelineTaskKind.Extract =>
            $"{draft.Id}:{lineEnding}"
            + $"SELECT {(ColumnNames(draft.Columns) is { Count: > 0 } picked ? string.Join(", ", picked) : "*")}{lineEnding}"
            + $"INTO #{TempName(draft.Target)}{lineEnding}"
            + $"FROM {draft.Connection}.{draft.Table!.Trim()}"
            + (string.IsNullOrWhiteSpace(draft.Condition) ? string.Empty : $"{lineEnding}WHERE {draft.Condition.Trim()}")
            + ";",

        PipelineTaskKind.Load =>
            $"{draft.Id}:{lineEnding}"
            + $"INSERT INTO {draft.Connection}.{draft.Table!.Trim()} ({string.Join(", ", ColumnNames(draft.Columns))}){lineEnding}"
            + $"SELECT {string.Join(", ", ColumnNames(draft.Columns))}{lineEnding}"
            + $"FROM #{TempName(draft.Source)};",

        PipelineTaskKind.Upsert => RenderUpsert(draft, lineEnding),

        // ── Transforming ─────────────────────────────────────────────────────
        PipelineTaskKind.Reshape =>
            $"{draft.Id}:{lineEnding}"
            + $"SELECT {string.Join(", ", ReshapeColumns(draft))}{lineEnding}"
            + $"INTO #{TempName(draft.Target)}{lineEnding}"
            + $"FROM #{TempName(draft.Source)}"
            + (string.IsNullOrWhiteSpace(draft.Condition) ? string.Empty : $"{lineEnding}WHERE {draft.Condition.Trim()}")
            + ";",

        PipelineTaskKind.Join =>
            $"{draft.Id}:{lineEnding}"
            + $"SELECT l.*, {string.Join(", ", ColumnNames(draft.Columns).Select(column => $"r.{column}"))}{lineEnding}"
            + $"INTO #{TempName(draft.Target)}{lineEnding}"
            + $"FROM #{TempName(draft.Source)} AS l{lineEnding}"
            + $"{JoinKeyword(draft.JoinType)} #{TempName(draft.Right)} AS r{lineEnding}"
            + $"    ON {string.Join(" AND ", ColumnNames(draft.Keys).Select(key => $"l.{key} = r.{key}"))};",

        PipelineTaskKind.Summarise =>
            $"{draft.Id}:{lineEnding}"
            + $"SELECT {string.Join(", ", ColumnNames(draft.Columns).Append(draft.Measures!.Trim()))}{lineEnding}"
            + $"INTO #{TempName(draft.Target)}{lineEnding}"
            + $"FROM #{TempName(draft.Source)}"
            + (ColumnNames(draft.Columns) is { Count: > 0 } groups ? $"{lineEnding}GROUP BY {string.Join(", ", groups)}" : string.Empty)
            + ";",

        // ── Checking and tidying ─────────────────────────────────────────────
        PipelineTaskKind.ExpectSchema =>
            $"{draft.Id}:{lineEnding}"
            + $"EXPECT SCHEMA #{TempName(draft.Source)} ({lineEnding}"
            + string.Join($",{lineEnding}", SchemaEntries(draft.Schema).Select(entry => $"    {entry}"))
            + $"{lineEnding}){(draft.WarnOnly ? " ON DRIFT WARN" : string.Empty)};",

        PipelineTaskKind.DropTemp =>
            $"{draft.Id}:{lineEnding}DROP TABLE #{TempName(draft.Source)};",

        _ => throw new ArgumentOutOfRangeException(nameof(draft), draft.Kind, "Unknown pipeline task kind."),
    };

    /// <summary>
    /// A reshape's select list: the columns kept (every one when none is picked) and then the
    /// calculated ones, so an added column always sits after what it was calculated from.
    /// </summary>
    private static IEnumerable<string> ReshapeColumns(PipelineTaskDraft draft)
    {
        var kept = ColumnNames(draft.Columns);
        if (kept.Count == 0) kept.Add("*");
        return string.IsNullOrWhiteSpace(draft.Derived) ? kept : kept.Append(draft.Derived.Trim());
    }

    /// <summary>
    /// A MERGE on the draft's keys. The other columns are updated where a row matches and every column
    /// is inserted where one does not; with only keys there is nothing to update, so the WHEN MATCHED
    /// clause is left out rather than written empty.
    /// </summary>
    private static string RenderUpsert(PipelineTaskDraft draft, string lineEnding)
    {
        var keys = ColumnNames(draft.Keys);
        var others = ColumnNames(draft.Columns)
            .Where(column => !keys.Contains(column, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var all = keys.Concat(others).ToList();

        var text = new StringBuilder()
            .Append($"{draft.Id}:{lineEnding}")
            .Append($"MERGE INTO {draft.Connection}.{draft.Table!.Trim()} AS tgt{lineEnding}")
            .Append($"USING #{TempName(draft.Source)} AS src{lineEnding}")
            .Append($"    ON {string.Join(" AND ", keys.Select(key => $"tgt.{key} = src.{key}"))}{lineEnding}");
        if (others.Count > 0)
        {
            text.Append($"WHEN MATCHED THEN{lineEnding}")
                .Append($"    UPDATE SET {string.Join(", ", others.Select(column => $"tgt.{column} = src.{column}"))}{lineEnding}");
        }

        return text
            .Append($"WHEN NOT MATCHED THEN{lineEnding}")
            .Append($"    INSERT ({string.Join(", ", all)}){lineEnding}")
            .Append($"    VALUES ({string.Join(", ", all.Select(column => $"src.{column}"))});")
            .ToString();
    }

    /// <summary>A labelled file or directory statement over one path.</summary>
    private static string Path1(PipelineTaskDraft draft, string verb, string lineEnding) =>
        $"{draft.Id}:{lineEnding}{verb} {Literal(draft.Source)};";

    /// <summary>A labelled file or directory statement over a source and a destination.</summary>
    private static string Path2(PipelineTaskDraft draft, string verb, string lineEnding) =>
        $"{draft.Id}:{lineEnding}{verb} {Literal(draft.Source)} TO {Literal(draft.Target)};";

    /// <summary>A single-quoted ETL-SQL string literal with embedded quotes doubled.</summary>
    private static string Literal(string? value) =>
        "'" + (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string RenderBody(string? body, string lineEnding)
    {
        var lines = (body ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .SkipWhile(string.IsNullOrWhiteSpace)
            .ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) lines.Add("SELECT 1;");

        // A body read back from the script already carries its indentation; indenting it again would
        // push every line four spaces further right on each edit. Only flush-left text is indented.
        var prefix = lines.Where(line => !string.IsNullOrWhiteSpace(line)).All(line => char.IsWhiteSpace(line[0]))
            ? string.Empty
            : "    ";
        var indented = lines.Select(line => string.IsNullOrWhiteSpace(line) ? string.Empty : prefix + line.TrimEnd());
        return lineEnding + string.Join(lineEnding, indented) + lineEnding;
    }

    private static bool SameText(string left, string? right) =>
        string.Equals(
            left.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'),
            (right ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'),
            StringComparison.Ordinal);

    /// <summary>
    /// The span a move or a delete takes with it: the task, the line it sits on, and the
    /// <c>-- @after:</c> declaration above it.
    ///
    /// <para>The tag has to travel with the task. Left behind, it lands above whatever moves up into
    /// its place, silently handing one task's dependencies to another — and the task that was moved
    /// loses the declaration it was moved to satisfy. The status <c>DECLARE</c> a guarded task
    /// writes to travels for the same reason.</para>
    /// </summary>
    internal static (int Start, int End) RemovableSpan(string script, PipelineTask task)
    {
        var (declarationStart, declarationEnd) = StatusDeclarationSpan(script, task);
        var (tagStart, tagEnd) = DependencyTagSpan(script, task.StartOffset);
        var start = declarationEnd > declarationStart ? declarationStart
            : tagEnd > tagStart ? tagStart
            : task.StartOffset;

        while (start > 0 && (script[start - 1] == ' ' || script[start - 1] == '\t')) start--;
        if (start > 0 && script[start - 1] == '\n')
        {
            start--;
            if (start > 0 && script[start - 1] == '\r') start--;
        }

        return (start, EndOfLine(script, task.EndOffset));
    }

    /// <summary>Where the first task should land when it is moved to the head of the flow.</summary>
    private static int FirstTaskAnchor(string script, IReadOnlyList<PipelineTask> tasks)
    {
        var first = tasks.FirstOrDefault();
        if (first is null) return script.Length;

        // Before the first existing task, but after whatever precedes it — CREATE CONNECTION, above
        // all, which every task depends on and which the canvas does not model.
        var (start, _) = RemovableSpan(script, first);
        return Math.Max(start, 0);
    }

    internal static int EndOfLine(string script, int offset)
    {
        var end = Math.Clamp(offset, 0, script.Length);
        while (end < script.Length && script[end] != '\n' && script[end] != '\r') end++;
        if (end < script.Length && script[end] == '\r') end++;
        if (end < script.Length && script[end] == '\n') end++;
        return end;
    }

    private static bool NeedsBlankLineBefore(string script, int offset)
    {
        if (offset <= 0) return false;
        var text = script[..offset];
        if (text.TrimEnd().Length == 0) return false;
        return !text.EndsWith("\n\n", StringComparison.Ordinal) && !text.EndsWith("\n\r\n", StringComparison.Ordinal);
    }

    private static string Splice(string script, int start, int end, string text) =>
        script[..Math.Clamp(start, 0, script.Length)]
        + text
        + script[Math.Clamp(end, 0, script.Length)..];

    /// <summary>Collapses the run of blank lines a relocation can leave behind, and nothing else.</summary>
    private static string Tidy(string script, string lineEnding)
    {
        var tripled = lineEnding + lineEnding + lineEnding;
        while (script.Contains(tripled, StringComparison.Ordinal))
            script = script.Replace(tripled, lineEnding + lineEnding, StringComparison.Ordinal);
        return script;
    }

    /// <summary>
    /// The gate every edit passes: the result must parse cleanly, or the original script is returned
    /// with the reason. An edit that produces bytes the engine would reject is not an edit worth
    /// keeping, and a canvas that writes one has corrupted the author's file.
    /// </summary>
    private static PipelineEditResult Commit(string original, string patched)
    {
        if (!TryParse(patched, out _, out var error))
            return PipelineEditResult.Refused(original, $"The edit would not parse: {error}");
        return PipelineEditResult.Ok(patched);
    }

    /// <summary>Parses, treating a recovered-but-broken parse as a failure with its first error.</summary>
    internal static bool TryParse(string script, out Script ast, out string error)
    {
        ast = new Script();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(script)) return true;

        try
        {
            ast = new CoreParser(new Lexer(script).Tokenize(), script).Parse();
            var diagnostic = ast.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (diagnostic is null) return true;
            error = string.IsNullOrWhiteSpace(diagnostic.Message) ? "The script could not be parsed." : diagnostic.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = string.IsNullOrWhiteSpace(ex.Message) ? "The script could not be parsed." : ex.Message;
            return false;
        }
    }

    private static string DetectLineEnding(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
}
