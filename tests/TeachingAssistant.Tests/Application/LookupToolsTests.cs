using System.Reflection;
using System.Text;
using TeachingAssistant.Application.Contracts;
using TeachingAssistant.Application.Interfaces;
using TeachingAssistant.Application.Interfaces.Services;
using TeachingAssistant.Application.Models;
using TeachingAssistant.Application.Tools;
using TeachingAssistant.Domain.Grading;
using TeachingAssistant.Domain.Ingestion;
using TeachingAssistant.Domain.Profiling;

namespace TeachingAssistant.Tests.Application;

public class LookupToolsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly StubServices _services = new();
    private readonly FakeGradingPrinciples _principles = new();
    private readonly FakeCourseGuidance _guidance = new();
    private readonly FakePolicyRules _rules = new();
    private readonly FakeAssignmentNotes _notes = new();
    private readonly AgentRunContext _context = new();

    private LookupTools Tools()
    {
        return new LookupTools(_services, _services, _services, _services, _services, _principles, _guidance, _rules, _notes, _context);
    }

    [Fact]
    public void TheToolsAreMarked()
    {
        var names = typeof(LookupTools).GetMethods()
            .Select(m => m.GetCustomAttribute<AgentToolAttribute>()?.Name)
            .OfType<string>()
            .Order();

        Assert.Equal(["get_gradebook", "get_grading_guidance", "get_instructions", "get_review_queue", "get_submission_code"], names);
    }

    [Fact]
    public async Task GetInstructions_ReadsTheStatementAndTextFiles_AndListsWhatItCannotRead()
    {
        var text = Guid.NewGuid();
        var pdf = Guid.NewGuid();
        _services.Instructions = new StoredInstructionsResponse
        {
            VersionId = Guid.NewGuid(),
            Number = 2,
            VersionCount = 2,
            Title = "A2 Shapes",
            Description = "Create an interface Shape.",
            MaxPoints = 20,
            FetchedAt = Now,
            Files = [InstructionsFile(text, "tasks.txt", "text/plain"), InstructionsFile(pdf, "slides.pdf", "application/pdf")],
        };
        _services.InstructionFiles[text] = "Task 1: Circle (10 points)";
        _services.InstructionFiles[pdf] = "%PDF";

        var result = await Tools().GetInstructionsAsync("course-1", "a-2", TestContext.Current.CancellationToken);

        Assert.StartsWith("Instructions version 2 of 2, fetched 2026-12-01.\nTitle: A2 Shapes\nMaximum points: 20", result);
        Assert.Contains("Statement:\nCreate an interface Shape.", result);
        Assert.Contains("<file name=\"tasks.txt\">\nTask 1: Circle (10 points)\n</file>", result);
        Assert.Contains("- slides.pdf: not readable here", result);
        Assert.Equal(AgentLinkKind.Assignment, Assert.Single(_context.TakeLinks()).Kind);
    }

    [Fact]
    public async Task GetInstructions_WithoutStoredInstructions_SaysHowToGetThem()
    {
        var result = await Tools().GetInstructionsAsync("course-1", "a-2", TestContext.Current.CancellationToken);

        Assert.StartsWith("No instructions are stored for this assignment yet.", result);
    }

    [Fact]
    public async Task GetSubmissionCode_ListsTheFiles_AndShowsThemWithLineNumbers_WithoutTheName()
    {
        var version = AddSubmission();
        _services.Code[version] = new Dictionary<string, string>
        {
            ["src/Shape.java"] = "public interface Shape {\n    double area();\n}\n",
            ["src/Circle.java"] = "public class Circle {}\n",
        };

        var result = await Tools().GetSubmissionCodeAsync(
            "course-1", "a-2", "student-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("Version 2 of student id student-1's submission (latest is 2).", result);
        Assert.Contains("- src/Shape.java (", result);
        Assert.Contains("<file path=\"src/Shape.java\">\n   1  public interface Shape {\n   2      double area();\n   3  }\n</file>", result);
        Assert.Contains("<file path=\"src/Circle.java\">", result);
        Assert.DoesNotContain("Nino", result);
        Assert.Equal(AgentLinkKind.Submission, Assert.Single(_context.TakeLinks()).Kind);
    }

    [Fact]
    public async Task GetSubmissionCode_WithAPath_ShowsOnlyThatFile()
    {
        var version = AddSubmission();
        _services.Code[version] = new Dictionary<string, string>
        {
            ["src/Shape.java"] = "public interface Shape {}\n",
            ["src/Circle.java"] = "public class Circle {}\n",
        };

        var result = await Tools().GetSubmissionCodeAsync(
            "course-1", "a-2", "student-1", "src/circle.java", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("<file path=\"src/Circle.java\">\n   1  public class Circle {}\n</file>", result);
        Assert.DoesNotContain("Shape", result);
    }

    [Fact]
    public async Task GetSubmissionCode_WithAnUnknownVersion_ListsTheVersions()
    {
        AddSubmission();

        var result = await Tools().GetSubmissionCodeAsync(
            "course-1", "a-2", "student-1", versionNumber: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("This submission has no version 5; its versions are 1, 2.", result);
    }

    [Fact]
    public async Task GetReviewQueue_ListsTheCoursesDraftsAndUngradedWork_ByStudentId()
    {
        _services.Queue = new ReviewQueueResponse
        {
            Drafts =
            [
                Draft("course-1", "student-1", ReportStatus.InReview, isLatest: false),
                Draft("course-2", "student-9", null, isLatest: true),
            ],
            Ungraded =
            [
                new UngradedSubmissionItem
                {
                    VersionId = Guid.NewGuid(),
                    VersionNumber = 1,
                    CourseId = "course-1",
                    AssignmentId = "a-3",
                    AssignmentTitle = "A3 Lists",
                    SubmissionId = "sub-2",
                    StudentId = "student-2",
                    StudentName = "Giorgi",
                    Late = true,
                    FetchedAt = Now,
                },
            ],
        };

        var result = await Tools().GetReviewQueueAsync("course-1", TestContext.Current.CancellationToken);

        Assert.Contains("Drafts waiting for review: 1.", result);
        Assert.Contains("- A2 Shapes (assignment id a-2), student id student-1, version 2, a newer version was turned in since: "
            + "your report is saved, not approved yet, score 15 of 20, 1 major / 2 minor / 0 style mistakes", result);
        Assert.Contains("Turned in without an AI draft: 1.\n- A3 Lists (assignment id a-3), student id student-2, version 1, late", result);
        Assert.DoesNotContain("student-9", result);
        Assert.DoesNotContain("Nino", result);
        Assert.DoesNotContain("Giorgi", result);
    }

    [Fact]
    public async Task GetGradebook_ForOneStudent_AddsTheirGradePerAssignment_WithoutTheName()
    {
        _services.Book = new GradebookResponse
        {
            SyncedAt = Now,
            ClassAveragePercent = 81.5,
            Assignments =
            [
                new GradebookColumn { Id = "a-1", Title = "A1", MaxPoints = 10, Graded = 1, AwaitingGrade = 0, Missing = 0, AveragePercent = 90 },
                new GradebookColumn { Id = "a-2", Title = "A2", MaxPoints = 20, Graded = 0, AwaitingGrade = 1, Missing = 0 },
            ],
            Students =
            [
                new CourseStudentResponse
                {
                    Id = Guid.NewGuid(),
                    ExternalUserId = "student-1",
                    Name = "Nino",
                    Active = true,
                    TurnedIn = 2,
                    Missing = 0,
                    Late = 1,
                    OverallPercent = 90,
                    Earned = 9,
                    Possible = 10,
                    Results =
                    [
                        Result("a-1", GradeStatus.Graded, 9, late: false),
                        Result("a-2", GradeStatus.AwaitingGrade, null, late: true),
                    ],
                },
            ],
        };

        var result = await Tools().GetGradebookAsync("course-1", "student-1", TestContext.Current.CancellationToken);

        Assert.StartsWith("Classroom grades, synced 2026-12-01 10:00 UTC (sync_course refreshes them). Class average: 81.5%.", result);
        Assert.Contains("- A1 (assignment id a-1, no due date, max 10): 1 graded, 0 awaiting a grade, 0 missing, average 90%", result);
        Assert.Contains("- student id student-1: overall 90% (9 of 10 points), 2 turned in, 0 missing, 1 late", result);
        Assert.Contains("- A1: graded 9 of 10\n- A2: turned in, awaiting a grade, late", result);
        Assert.DoesNotContain("Nino", result);
    }

    [Fact]
    public async Task GetGradingGuidance_ReturnsTheLayersAsTheGraderGetsThem()
    {
        _principles.Add(1, "Follow the points", "Follow the points in the instructions.");
        _guidance.All.Add(new CourseGuidance("course-1", "The students are in grades 10-12.", Now));
        _rules.Add(1, "Trivial issues", "Trivial issues never cost points.");
        _notes.Add("a-2", 1, "Naming", "Deduct for incorrect naming.");

        var result = await Tools().GetGradingGuidanceAsync("course-1", "a-2", TestContext.Current.CancellationToken);

        Assert.Contains("How to grade:\n- Follow the points in the instructions.", result);
        Assert.Contains("The students are in grades 10-12.", result);
        Assert.Contains("- Trivial issues never cost points.", result);
        Assert.Contains("- Deduct for incorrect naming.", result);
        Assert.DoesNotContain("Assignment notes are not included", result);
    }

    [Fact]
    public async Task GetGradingGuidance_WithoutAnAssignment_LeavesOutTheNotes()
    {
        _principles.Add(1, "Follow the points", "Follow the points in the instructions.");
        _notes.Add("a-2", 1, "Naming", "Deduct for incorrect naming.");

        var result = await Tools().GetGradingGuidanceAsync("course-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Deduct for incorrect naming.", result);
        Assert.EndsWith("Assignment notes are not included; give an assignment id to add them.", result);
    }

    private Guid AddSubmission()
    {
        var latest = Guid.NewGuid();
        _services.Submissions.Add(new StoredSubmissionResponse
        {
            Id = Guid.NewGuid(),
            ExternalSubmissionId = "sub-1",
            StudentId = "student-1",
            StudentName = "Nino",
            Versions = [Version(Guid.NewGuid(), 1), Version(latest, 2)],
        });
        return latest;
    }

    private static StoredVersionResponse Version(Guid id, int number)
    {
        return new StoredVersionResponse
        {
            Id = id,
            Number = number,
            Status = VersionStatus.Ready,
            HasCode = true,
            FetchedAt = Now,
            Files = [],
        };
    }

    private static InstructionsFileResponse InstructionsFile(Guid id, string name, string mimeType)
    {
        return new InstructionsFileResponse
        {
            Id = id,
            Name = name,
            Origin = ContentOrigin.Drive,
            MimeType = mimeType,
            Status = ContentStatus.Stored,
            Stored = true,
        };
    }

    private static ReviewDraftItem Draft(string courseId, string studentId, ReportStatus? status, bool isLatest)
    {
        return new ReviewDraftItem
        {
            GradingId = Guid.NewGuid(),
            VersionId = Guid.NewGuid(),
            VersionNumber = 2,
            IsLatestVersion = isLatest,
            CourseId = courseId,
            AssignmentId = "a-2",
            AssignmentTitle = "A2 Shapes",
            SubmissionId = "sub-1",
            StudentId = studentId,
            StudentName = "Nino",
            Score = 15,
            MaxScore = 20,
            Major = 1,
            Minor = 2,
            Style = 0,
            CreatedAt = Now,
            ReportStatus = status,
        };
    }

    private static StudentAssignmentResult Result(string assignmentId, GradeStatus status, double? grade, bool late)
    {
        return new StudentAssignmentResult
        {
            AssignmentId = assignmentId,
            TurnedIn = true,
            Late = late,
            Missing = false,
            GradeStatus = status,
            Grade = grade,
        };
    }

    private sealed class StubServices : IInstructionsService, IDocumentReader, IStoredSubmissionService, IReviewQueueService, IGradebookService
    {
        public StoredInstructionsResponse? Instructions { get; set; }

        public Dictionary<Guid, string> InstructionFiles { get; } = new();

        public List<StoredSubmissionResponse> Submissions { get; } = [];

        public Dictionary<Guid, Dictionary<string, string>> Code { get; } = new();

        public ReviewQueueResponse Queue { get; set; } = new() { Drafts = [], Ungraded = [] };

        public GradebookResponse Book { get; set; } = new() { Assignments = [], Students = [] };

        public Task<StoredInstructionsResponse?> GetLatestAsync(string assignmentId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Instructions);
        }

        Task<StoredFileContent?> IInstructionsService.OpenFileAsync(string assignmentId, Guid contentId, CancellationToken cancellationToken)
        {
            return Task.FromResult(InstructionFiles.TryGetValue(contentId, out var text)
                ? new StoredFileContent { Content = new MemoryStream(Encoding.UTF8.GetBytes(text)), ContentType = "text/plain", FileName = "file" }
                : null);
        }

        public bool CanRead(string fileName, string? mediaType)
        {
            return false;
        }

        public ReadDocument? Read(byte[] content)
        {
            return null;
        }

        public Task<IReadOnlyList<StoredSubmissionResponse>> GetByAssignmentAsync(string assignmentId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<StoredSubmissionResponse>>(Submissions);
        }

        Task<StoredFileContent?> IStoredSubmissionService.OpenFileAsync(Guid contentId, CancellationToken cancellationToken)
        {
            return Task.FromResult<StoredFileContent?>(null);
        }

        public Task<ExtractionSummary> ReExtractAsync(string assignmentId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<CodeFileResponse>?> ListCodeAsync(Guid versionId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<CodeFileResponse>?>(Code.TryGetValue(versionId, out var files)
                ? files.Select(f => new CodeFileResponse { Path = f.Key, SizeBytes = f.Value.Length }).ToList()
                : null);
        }

        public Task<Stream?> OpenCodeFileAsync(Guid versionId, string path, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Stream?>(Code.TryGetValue(versionId, out var files) && files.TryGetValue(path, out var text)
                ? new MemoryStream(Encoding.UTF8.GetBytes(text))
                : null);
        }

        public Task<ReviewQueueResponse> GetAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Queue);
        }

        public Task<GradebookResponse> GetAsync(string courseId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Book);
        }

        public Task<byte[]> ExportCsvAsync(string courseId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
