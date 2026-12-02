using System.ComponentModel;
using System.Globalization;
using System.Text;
using TeachingAssistant.Application.Contracts;
using TeachingAssistant.Application.Exceptions;
using TeachingAssistant.Application.Interfaces;
using TeachingAssistant.Application.Interfaces.Services;
using TeachingAssistant.Application.Models;
using TeachingAssistant.Application.Services;
using TeachingAssistant.Domain.Grading;
using TeachingAssistant.Domain.Profiling;

namespace TeachingAssistant.Application.Tools;

public class LookupTools
{
    internal const int MaxTextLength = 20_000;
    internal const int MaxListed = 40;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".java", ".csv", ".json", ".xml", ".sql", ".properties", ".gradle", ".kts", ".yml", ".yaml", ".html",
    };

    private readonly IInstructionsService _instructions;
    private readonly IDocumentReader _documentReader;
    private readonly IStoredSubmissionService _storedSubmissions;
    private readonly IReviewQueueService _reviewQueue;
    private readonly IGradebookService _gradebook;
    private readonly IGradingPrincipleStore _principles;
    private readonly ICourseGuidanceStore _courseGuidance;
    private readonly IPolicyRuleStore _rules;
    private readonly IAssignmentNoteStore _notes;
    private readonly AgentRunContext _context;

    public LookupTools(
        IInstructionsService instructions, IDocumentReader documentReader, IStoredSubmissionService storedSubmissions,
        IReviewQueueService reviewQueue, IGradebookService gradebook, IGradingPrincipleStore principles,
        ICourseGuidanceStore courseGuidance, IPolicyRuleStore rules, IAssignmentNoteStore notes, AgentRunContext context)
    {
        _instructions = instructions;
        _documentReader = documentReader;
        _storedSubmissions = storedSubmissions;
        _reviewQueue = reviewQueue;
        _gradebook = gradebook;
        _principles = principles;
        _courseGuidance = courseGuidance;
        _rules = rules;
        _notes = notes;
        _context = context;
    }

    [AgentTool("get_instructions")]
    [Description(
        "Reads the stored instructions of one assignment, the same ones grading uses: the title, the maximum points, the task "
        + "statement and the attached files, with the text of text and Word files (PDFs and images are listed but cannot be "
        + "read here). It is free and makes no AI call. Use it whenever you need to know what the assignment asks for, for "
        + "example to explain a mistake, a score or a test case.")]
    public Task<string> GetInstructionsAsync(
        [Description("The id of the course")] string courseId,
        [Description("The id of the assignment")] string assignmentId,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            var instructions = await _instructions.GetLatestAsync(assignmentId, cancellationToken);
            if (instructions is null)
            {
                return "No instructions are stored for this assignment yet. fetch_submissions stores them together with the "
                    + "submissions (free, read-only); then call get_instructions again.";
            }

            _context.RecordLinks([new AgentLink
            {
                Kind = AgentLinkKind.Assignment,
                Label = "The assignment",
                CourseId = courseId,
                AssignmentId = assignmentId,
            }]);

            var fetched = instructions.FetchedAt.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var text = new StringBuilder();
            text.AppendLine($"Instructions version {instructions.Number} of {instructions.VersionCount}, fetched {fetched}.");
            text.AppendLine($"Title: {instructions.Title}");
            text.AppendLine(instructions.MaxPoints is { } max ? $"Maximum points: {Points(max)}" : "Maximum points: not set");
            text.AppendLine().AppendLine("Statement:");
            text.AppendLine(string.IsNullOrWhiteSpace(instructions.Description) ? "(none)" : instructions.Description.Trim());

            if (instructions.Files.Count > 0)
            {
                text.AppendLine().AppendLine("Attached files:");
                var budget = MaxTextLength;
                foreach (var file in instructions.Files)
                {
                    var content = file.Stored ? await ReadInstructionsFileAsync(assignmentId, file, cancellationToken) : null;
                    if (content is null)
                    {
                        text.AppendLine($"- {file.Name}: not readable here (for example a PDF, an image or a link); grading receives "
                            + "it as a file when it can.");
                        continue;
                    }

                    var shown = Cut(content, budget);
                    budget = Math.Max(0, budget - shown.Length);
                    text.AppendLine($"- {file.Name}:").AppendLine($"<file name=\"{file.Name}\">").AppendLine(shown).AppendLine("</file>");
                }
            }

            return text.ToString().ReplaceLineEndings("\n").TrimEnd();
        });
    }

    [AgentTool("get_submission_code")]
    [Description(
        "Reads the code one student turned in for one assignment, from the stored copy (the same code grading reads), with line "
        + "numbers so you can match the lines of a mistake. Without a path it lists the files and shows as many as fit; with a "
        + "path it shows that one file. It reads the latest version unless you give a version number. It is free and makes no "
        + "AI call. Never run, compile or execute the code; only read it.")]
    public Task<string> GetSubmissionCodeAsync(
        [Description("The id of the course")] string courseId,
        [Description("The id of the assignment")] string assignmentId,
        [Description("The student id, as returned by list_submissions or find_students")] string studentId,
        [Description("One file's path exactly as listed, to read only that file; leave it out to list the files and read as many as fit")] string? path = null,
        [Description("The version number to read; leave it out for the latest version")] int? versionNumber = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            var submission = (await _storedSubmissions.GetByAssignmentAsync(assignmentId, cancellationToken))
                .FirstOrDefault(s => s.StudentId == studentId);
            if (submission is null || submission.Versions.Count == 0)
            {
                return "No turned-in work of this student is stored for this assignment. fetch_submissions stores it (free, "
                    + "read-only); then call get_submission_code again.";
            }

            var version = versionNumber is { } number
                ? submission.Versions.FirstOrDefault(v => v.Number == number)
                : submission.Versions.MaxBy(v => v.Number);
            if (version is null)
            {
                var numbers = string.Join(", ", submission.Versions.Select(v => v.Number).Order());
                return $"This submission has no version {versionNumber}; its versions are {numbers}.";
            }

            if (!version.HasCode)
            {
                var detail = version.ExtractionDetail ?? version.StatusDetail;
                return $"Version {version.Number} has no extracted code{(detail is null ? "." : $": {detail}")}";
            }

            var files = await _storedSubmissions.ListCodeAsync(version.Id, cancellationToken);
            if (files is null || files.Count == 0)
            {
                return $"Version {version.Number} has no code files.";
            }

            _context.RecordLinks([new AgentLink
            {
                Kind = AgentLinkKind.Submission,
                Label = "The submission",
                CourseId = courseId,
                AssignmentId = assignmentId,
                SubmissionId = submission.ExternalSubmissionId,
                StudentId = studentId,
            }]);

            var header = $"Version {version.Number} of student id {studentId}'s submission (latest is {submission.Versions.Max(v => v.Number)}).";
            if (path is not null)
            {
                var file = files.FirstOrDefault(f => f.Path == path)
                    ?? files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (file is null)
                {
                    return $"{header} It has no file '{path}'. Its files are:\n{string.Join("\n", files.Select(f => $"- {f.Path}"))}";
                }

                var content = await ReadCodeFileAsync(version.Id, file.Path, cancellationToken);
                return content is null
                    ? $"{header} '{file.Path}' is not a text file."
                    : $"{header}\n{FileBlock(file.Path, Cut(content, MaxTextLength))}";
            }

            var text = new StringBuilder(header).AppendLine();
            text.AppendLine($"Files ({files.Count}):");
            foreach (var file in files)
            {
                text.AppendLine($"- {file.Path} ({file.SizeBytes} bytes)");
            }

            var budget = MaxTextLength;
            var left = new List<string>();
            foreach (var file in files)
            {
                if (budget <= 0)
                {
                    left.Add(file.Path);
                    continue;
                }

                var content = await ReadCodeFileAsync(version.Id, file.Path, cancellationToken);
                if (content is null)
                {
                    continue;
                }

                if (content.Length > budget)
                {
                    left.Add(file.Path);
                    continue;
                }

                budget -= content.Length;
                text.AppendLine().AppendLine(FileBlock(file.Path, content));
            }

            if (left.Count > 0)
            {
                text.AppendLine().AppendLine(
                    $"Not shown, to keep this short: {string.Join(", ", left)}. Call again with a path to read one of them.");
            }

            return text.ToString().ReplaceLineEndings("\n").TrimEnd();
        });
    }

    [AgentTool("get_review_queue")]
    [Description(
        "Lists what is waiting for the teacher: AI drafts not approved yet (not reviewed, or a saved report still in review) and "
        + "turned-in work that has no AI draft yet, with the assignment, the student id, the version, the score and the "
        + "mistakes per severity. Students are given by id; list_submissions or find_students gives their names. It is free and "
        + "makes no AI call. Use it when the teacher asks what still needs reviewing or grading.")]
    public Task<string> GetReviewQueueAsync(
        [Description("The id of the course to limit it to; leave it out for every course")] string? courseId = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            var queue = await _reviewQueue.GetAsync(cancellationToken);
            var drafts = queue.Drafts.Where(d => courseId is null || d.CourseId == courseId).ToList();
            var ungraded = queue.Ungraded.Where(u => courseId is null || u.CourseId == courseId).ToList();
            if (drafts.Count == 0 && ungraded.Count == 0)
            {
                return "Nothing is waiting: every stored submission has an approved report or no turned-in work.";
            }

            var text = new StringBuilder();
            text.AppendLine($"Drafts waiting for review: {drafts.Count}.");
            foreach (var draft in drafts.Take(MaxListed))
            {
                text.AppendLine(Describe(draft, courseId is null));
            }

            More(text, drafts.Count);
            text.AppendLine().AppendLine($"Turned in without an AI draft: {ungraded.Count}.");
            foreach (var item in ungraded.Take(MaxListed))
            {
                text.AppendLine(Describe(item, courseId is null));
            }

            More(text, ungraded.Count);
            return text.ToString().ReplaceLineEndings("\n").TrimEnd();
        });
    }

    [AgentTool("get_gradebook")]
    [Description(
        "Reads the course gradebook from Google Classroom as last synced: per assignment how many students are graded, awaiting "
        + "a grade or missing and the average, and per student id the overall percentage, points and how many assignments were "
        + "turned in, missed or late; with a student id, also that student's grade on each assignment. These are the grades in "
        + "Classroom, not the AI drafts or reports in this tool (get_grading reads those). Students are given by id; "
        + "find_students gives their names. It is free and makes no AI call.")]
    public Task<string> GetGradebookAsync(
        [Description("The id of the course")] string courseId,
        [Description("A student id, to add that student's grade on each assignment; leave it out for the whole class")] string? studentId = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(async () =>
        {
            var book = await _gradebook.GetAsync(courseId, cancellationToken);
            if (book.Assignments.Count == 0 || book.Students.Count == 0)
            {
                return "The gradebook is empty: the course has not been synced yet, or it has no assignments or students. "
                    + "sync_course syncs it (free, read-only).";
            }

            var synced = book.SyncedAt is { } at
                ? $"synced {at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC"
                : "never synced";
            var text = new StringBuilder();
            text.AppendLine($"Classroom grades, {synced} (sync_course refreshes them). Class average: {Percent(book.ClassAveragePercent)}.");
            text.AppendLine().AppendLine("Assignments:");
            foreach (var column in book.Assignments)
            {
                text.AppendLine($"- {column.Title} (assignment id {column.Id}, {Due(column.DueAt)}, max {Points(column.MaxPoints)}): "
                    + $"{column.Graded} graded, {column.AwaitingGrade} awaiting a grade, {column.Missing} missing, "
                    + $"average {Percent(column.AveragePercent)}");
            }

            var students = studentId is null ? book.Students : book.Students.Where(s => s.ExternalUserId == studentId).ToList();
            if (students.Count == 0)
            {
                return $"{text.ToString().ReplaceLineEndings("\n").TrimEnd()}\n\nNo student with id {studentId} is in this course.";
            }

            text.AppendLine().AppendLine("Students:");
            foreach (var student in students)
            {
                text.AppendLine($"- student id {student.ExternalUserId}{(student.Active ? "" : " (no longer enrolled)")}: overall "
                    + $"{Percent(student.OverallPercent)} ({Points(student.Earned)} of {Points(student.Possible)} points), "
                    + $"{student.TurnedIn} turned in, {student.Missing} missing, {student.Late} late");
            }

            if (studentId is not null)
            {
                var student = students[0];
                text.AppendLine().AppendLine($"Student id {studentId} per assignment:");
                foreach (var column in book.Assignments)
                {
                    var result = student.Results.FirstOrDefault(r => r.AssignmentId == column.Id);
                    text.AppendLine($"- {column.Title}: {Describe(result, column.MaxPoints)}");
                }
            }

            return text.ToString().ReplaceLineEndings("\n").TrimEnd();
        });
    }

    [AgentTool("get_grading_guidance")]
    [Description(
        "Reads the teacher's grading layers exactly as the grader receives them, in order: the grading principles, the course "
        + "guidance, the grading policy rules and, with an assignment id, that assignment's notes; a later layer wins where they "
        + "differ. It is free and makes no AI call. Use it to explain why a grading deducted or did not deduct points, by naming "
        + "the rule behind it, and when the teacher asks about their rubric or rules. You cannot change them; the teacher edits "
        + "them on the Rubric and policy page, and you can suggest wording.")]
    public async Task<string> GetGradingGuidanceAsync(
        [Description("The id of the course")] string courseId,
        [Description("The id of an assignment, to include its notes; leave it out for the course's layers only")] string? assignmentId = null,
        CancellationToken cancellationToken = default)
    {
        var principles = await _principles.GetActiveAsync(cancellationToken);
        var guidance = await _courseGuidance.FindAsync(courseId, cancellationToken);
        var rules = await _rules.GetActiveAsync(cancellationToken);
        var notes = assignmentId is null ? null : await _notes.GetActiveAsync(assignmentId, cancellationToken);
        var sections = GradingPromptSections.Build(principles, guidance?.Text, rules, notes);
        if (string.IsNullOrWhiteSpace(sections))
        {
            return "No grading principles, course guidance, rules or notes are set; the grader follows only its fixed prompt.";
        }

        var notesLine = assignmentId is null
            ? "Assignment notes are not included; give an assignment id to add them."
            : notes is { Count: > 0 } ? "" : "This assignment has no notes.";
        return $"The grading layers as the grader receives them, after its fixed prompt (output format and how to read the build "
            + $"and test results, not shown here):\n\n{sections}{(notesLine.Length > 0 ? $"\n\n{notesLine}" : "")}";
    }

    private async Task<string?> ReadInstructionsFileAsync(
        string assignmentId, InstructionsFileResponse file, CancellationToken cancellationToken)
    {
        var stored = await _instructions.OpenFileAsync(assignmentId, file.Id, cancellationToken);
        if (stored is null)
        {
            return null;
        }

        byte[] bytes;
        await using (stored.Content)
        {
            using var buffer = new MemoryStream();
            await stored.Content.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        if (IsText(file.Name, file.MimeType))
        {
            var text = Encoding.UTF8.GetString(bytes);
            return text.Contains('\0') ? null : text;
        }

        if (_documentReader.CanRead(file.Name, file.MimeType) && _documentReader.Read(bytes) is { } document)
        {
            return document.Text;
        }

        return null;
    }

    private async Task<string?> ReadCodeFileAsync(Guid versionId, string path, CancellationToken cancellationToken)
    {
        var stream = await _storedSubmissions.OpenCodeFileAsync(versionId, path, cancellationToken);
        if (stream is null)
        {
            return null;
        }

        await using (stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return text.Contains('\0') ? null : text;
        }
    }

    private static bool IsText(string name, string? mimeType)
    {
        return mimeType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true || TextExtensions.Contains(Path.GetExtension(name));
    }

    private static string FileBlock(string path, string content)
    {
        var lines = content.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var numbered = lines.Select((line, index) => $"{index + 1,4}  {line}");
        return $"<file path=\"{path}\">\n{string.Join("\n", numbered)}\n</file>";
    }

    private static string Cut(string text, int budget)
    {
        if (text.Length <= budget)
        {
            return text;
        }

        return budget <= 0 ? "(left out, to keep this short)" : text[..budget] + "\n… (cut, to keep this short)";
    }

    private static string Describe(ReviewDraftItem draft, bool withCourse)
    {
        var state = draft.ReportStatus switch
        {
            ReportStatus.InReview => "your report is saved, not approved yet",
            _ => "AI draft, not reviewed yet",
        };
        var newer = draft.IsLatestVersion ? "" : ", a newer version was turned in since";
        var score = draft.Score is { } value ? $"score {Points(value)} of {Points(draft.MaxScore)}" : "no score";
        return $"- {Assignment(draft.AssignmentTitle, draft.AssignmentId, draft.CourseId, withCourse)}, student id {draft.StudentId}, "
            + $"version {draft.VersionNumber}{newer}: {state}, {score}, {draft.Major} major / {draft.Minor} minor / {draft.Style} style mistakes";
    }

    private static string Describe(UngradedSubmissionItem item, bool withCourse)
    {
        var fetched = item.FetchedAt.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"- {Assignment(item.AssignmentTitle, item.AssignmentId, item.CourseId, withCourse)}, student id {item.StudentId}, "
            + $"version {item.VersionNumber}{(item.Late ? ", late" : "")}, fetched {fetched}";
    }

    private static string Describe(StudentAssignmentResult? result, double? maxPoints)
    {
        if (result is null)
        {
            return "not turned in";
        }

        var late = result.Late ? ", late" : "";
        return result.GradeStatus switch
        {
            GradeStatus.Graded => $"graded {Points(result.Grade)} of {Points(maxPoints)}{late}",
            GradeStatus.AwaitingGrade => $"turned in, awaiting a grade{late}",
            GradeStatus.Missing => "missing",
            GradeStatus.NotDue => result.TurnedIn ? "turned in, not due yet" : "not due yet",
            _ => "not turned in",
        };
    }

    private static string Assignment(string? title, string assignmentId, string courseId, bool withCourse)
    {
        var course = withCourse ? $", course id {courseId}" : "";
        return $"{title ?? "Untitled assignment"} (assignment id {assignmentId}{course})";
    }

    private static void More(StringBuilder text, int count)
    {
        if (count > MaxListed)
        {
            text.AppendLine($"… and {count - MaxListed} more.");
        }
    }

    private static string Due(DateTimeOffset? dueAt)
    {
        return dueAt is { } at ? $"due {at.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : "no due date";
    }

    private static string Percent(double? percent)
    {
        return percent is { } value ? $"{value.ToString("0.#", CultureInfo.InvariantCulture)}%" : "none yet";
    }

    private static string Points(double? points)
    {
        return points?.ToString("0.##", CultureInfo.InvariantCulture) ?? "?";
    }

    private static async Task<string> RunAsync(Func<Task<string>> tool)
    {
        try
        {
            return await tool();
        }
        catch (Exception ex) when (ex is SubmissionSourceNotConnectedException or SubmissionSourceNotFoundException
            or SubmissionSourceUnavailableException or InvalidRequestException)
        {
            return $"Failed: {ex.Message}";
        }
    }
}
