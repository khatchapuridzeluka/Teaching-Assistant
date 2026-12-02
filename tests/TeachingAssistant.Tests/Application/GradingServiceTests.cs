using System.Text;
using System.Text.Json;
using TeachingAssistant.Application.Contracts;
using TeachingAssistant.Application.Exceptions;
using TeachingAssistant.Application.Interfaces;
using TeachingAssistant.Application.Models;
using TeachingAssistant.Application.Services;
using TeachingAssistant.Domain.Grading;
using TeachingAssistant.Domain.Ingestion;
using TeachingAssistant.Domain.Testing;

namespace TeachingAssistant.Tests.Application;

public class GradingServiceTests
{
    private const string StudentName = "Nino Beridze";
    private const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private readonly FakeStore _store = new();
    private readonly FakeInstructionsStore _instructions = new();
    private readonly FakeStorage _storage = new();
    private readonly RecordingModel _model = new();
    private readonly FakeWordReader _wordReader = new();
    private readonly FakeGradingStore _gradings = new();
    private readonly FakeGradingPrinciples _principles = new();
    private readonly FakeCourseGuidance _courseGuidance = new();
    private readonly FakePolicyRules _rules = new();
    private readonly FakeAssignmentNotes _notes = new();
    private readonly FakeSandbox _sandbox = new() { Unavailable = "Docker is not running." };
    private readonly FakeTestSets _testSets = new();
    private readonly FakeTestRuns _testRuns = new();

    private readonly ModelCallContext _callContext = new();

    private GradingService Service() =>
        new(_store, _instructions, _storage, _wordReader, _model, _gradings, _principles, _courseGuidance, _rules, _notes,
            new JavaBuildCheck(_sandbox, _storage),
            new TestRunner(_testSets, _testRuns, _store, new JavaBuildCheck(_sandbox, _storage), _sandbox, _model, _callContext, TimeProvider.System),
            _callContext, TimeProvider.System);

    [Fact]
    public async Task TheSystemPrompt_SendsTheAssignmentsActiveNotes_AsALastBlock_AfterTheCachedRules()
    {
        _principles.Add(1, "First", "Follow the points in the instructions.");
        _rules.Add(1, "Names", "Names fixed by the instructions cost 3 points.");
        _notes.Add("a-1", 1, "Pattern", "The Strategy pattern is the point of this task.");
        _notes.Add("a-1", 2, "Gone", "A deleted note.").Delete(DateTimeOffset.UtcNow);
        _notes.Add("a-2", 1, "Lists", "Use an ArrayList, not an array.");

        var principles = await _principles.GetActiveAsync(TestContext.Current.CancellationToken);
        var rules = await _rules.GetActiveAsync(TestContext.Current.CancellationToken);

        var first = GradingService.SystemPromptFor(principles, null, rules, await _notes.GetActiveAsync("a-1", TestContext.Current.CancellationToken));
        var second = GradingService.SystemPromptFor(principles, null, rules, await _notes.GetActiveAsync("a-2", TestContext.Current.CancellationToken));

        Assert.Equal(2, first.Count);
        Assert.True(first[0].CacheAfter);
        Assert.False(first[1].CacheAfter);
        Assert.EndsWith("cost 3 points.", first[0].Text);
        Assert.StartsWith("Assignment notes (", first[1].Text);
        Assert.EndsWith("):\n- The Strategy pattern is the point of this task.", first[1].Text);
        Assert.DoesNotContain("A deleted note.", first[1].Text);

        Assert.Equal(first[0], second[0]);
        Assert.NotEqual(first[1], second[1]);
    }

    [Fact]
    public async Task TheSystemPrompt_WithoutNotes_IsOneCachedBlock()
    {
        var principles = await _principles.GetActiveAsync(TestContext.Current.CancellationToken);
        var rules = await _rules.GetActiveAsync(TestContext.Current.CancellationToken);

        var system = GradingService.SystemPromptFor(principles, null, rules, []);

        Assert.True(Assert.Single(system).CacheAfter);
    }

    [Fact]
    public async Task TheSystemPrompt_PutsTheCourseGuidanceBetweenThePrinciplesAndTheRules()
    {
        _principles.Add(1, "First", "Follow the points in the instructions.");

        _rules.Add(1, "Names", "Names fixed by the instructions cost 3 points.");
        var principles = await _principles.GetActiveAsync(TestContext.Current.CancellationToken);
        var rules = await _rules.GetActiveAsync(TestContext.Current.CancellationToken);

        var system = GradingService.SystemPromptFor(principles, "  Second-year students; be firm about names.  ", rules).Single().Text;
        var without = GradingService.SystemPromptFor(principles, null, rules).Single().Text;

        Assert.Contains("- Follow the points in the instructions.\n\nCourse guidance (", system);
        Assert.Contains("):\nSecond-year students; be firm about names.\n\nGrading policy", system);
        Assert.DoesNotContain("Course guidance", without);
    }

    [Fact]
    public async Task TheSystemPrompt_ListsTheActivePrinciplesInOrder_ThenTheRules()
    {
        _principles.Add(2, "Second", "Judge by reading the code.");
        _principles.Add(1, "First", "Follow the points in the instructions.");
        _principles.Add(3, "Gone", "A deleted principle.").Delete(DateTimeOffset.UtcNow);

        _rules.Add(2, "Second rule", "Comments cost nothing.");
        _rules.Add(1, "First rule", "Names fixed by the instructions cost 3 points.");
        _rules.Add(3, "Gone rule", "A deleted rule.").Delete(DateTimeOffset.UtcNow);

        var principles = await _principles.GetActiveAsync(TestContext.Current.CancellationToken);
        var rules = await _rules.GetActiveAsync(TestContext.Current.CancellationToken);

        var system = GradingService.SystemPromptFor(principles, null, rules).Single().Text;
        var noRules = GradingService.SystemPromptFor(principles, null, []).Single().Text;

        Assert.Contains("How to grade:\n- Follow the points in the instructions.\n- Judge by reading the code.\n\nGrading policy", system);
        Assert.EndsWith("):\n- Names fixed by the instructions cost 3 points.\n- Comments cost nothing.", system);
        Assert.True(system.IndexOf("Your answer", StringComparison.Ordinal) < system.IndexOf("How to grade:", StringComparison.Ordinal));
        Assert.DoesNotContain("A deleted principle.", system);
        Assert.DoesNotContain("A deleted rule.", system);
        Assert.DoesNotContain("Grading policy", noRules);
    }

    [Fact]
    public async Task PlanGradeAll_SkipsVersionsWithADraftThatIsNotDiscarded_AndKeepsTheRest()
    {
        _instructions.Store("Write a zoo.");
        _storage.Code["Main.java"] = "class Main {}";
        var drafted = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        var discarded = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        var fresh = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _gradings.Add(Draft(drafted));
        var thrownAway = Draft(discarded);
        thrownAway.Discard(DateTimeOffset.UtcNow);
        _gradings.Add(thrownAway);

        var plan = await Service().PlanGradeAllAsync("course-1", "assignment-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(new[] { discarded, fresh }.Order(), plan.VersionIds.Order());
        Assert.Equal((3, 1, 0), (plan.Students, plan.AlreadyDrafted, plan.NoWork));
        Assert.Empty(plan.Problems);
    }

    [Fact]
    public async Task PlanGradeAll_IncludingDrafted_GradesEveryVersionAgain()
    {
        _instructions.Store("Write a zoo.");
        _storage.Code["Main.java"] = "class Main {}";
        var drafted = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        var fresh = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _gradings.Add(Draft(drafted));

        var plan = await Service().PlanGradeAllAsync("course-1", "assignment-1", regrade: true, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { drafted, fresh }.Order(), plan.VersionIds.Order());
        Assert.Equal(1, plan.AlreadyDrafted);
    }

    [Fact]
    public async Task PlanGradeAll_WithoutStoredInstructions_ListsTheProblem_AndQueuesNothing()
    {
        _storage.Code["Main.java"] = "class Main {}";
        _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));

        var plan = await Service().PlanGradeAllAsync("course-1", "assignment-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(plan.VersionIds);
        Assert.Contains(StudentName, Assert.Single(plan.Problems));
    }

    [Fact]
    public async Task PlanGradeStudent_SkipsDraftedAssignments_OtherStudents_AndListsAssignmentsThatCannotBeGraded()
    {
        _instructions.Store("Write a zoo.");
        _storage.Code["Main.java"] = "class Main {}";
        var a1 = _store.AddVersionFor("assignment-1", "ria", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        var a4 = _store.AddVersionFor("assignment-4", "ria", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        var a5 = _store.AddVersionFor("assignment-5", "ria", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _store.AddVersionFor("assignment-1", "someone-else", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _gradings.Add(Draft(a4));

        var plan = await Service().PlanGradeStudentAsync("course-1", "ria", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([a1], plan.VersionIds);
        Assert.Equal((3, 1), (plan.Students, plan.AlreadyDrafted));
        Assert.Equal("assignment-1", plan.AssignmentIds![a1]);
        Assert.False(plan.AssignmentIds.ContainsKey(a5));
        Assert.Contains("instructions are not stored", Assert.Single(plan.Problems));
    }

    [Fact]
    public async Task PlanGradeStudent_WithRegrade_IncludesDraftedAssignments()
    {
        _instructions.Store("Write a zoo.");
        _storage.Code["Main.java"] = "class Main {}";
        var drafted = _store.AddVersionFor("assignment-1", "ria", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _gradings.Add(Draft(drafted));

        var skipped = await Service().PlanGradeStudentAsync("course-1", "ria", cancellationToken: TestContext.Current.CancellationToken);
        var plan = await Service().PlanGradeStudentAsync("course-1", "ria", regrade: true, TestContext.Current.CancellationToken);

        Assert.Empty(skipped.VersionIds);
        Assert.Equal([drafted], plan.VersionIds);
    }

    [Fact]
    public async Task PlanGradeStudent_TellsTurnedInButNotFetchedApartFromNotSubmitted()
    {
        _instructions.Store("Write a zoo.");
        _storage.Code["Main.java"] = "class Main {}";
        var graded = _store.AddVersionFor("assignment-1", "ria", Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _store.AddWithoutWork("assignment-3", "ria", "RETURNED");
        _store.AddWithoutWork("assignment-4", "ria", "CREATED");

        var plan = await Service().PlanGradeStudentAsync("course-1", "ria", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([graded], plan.VersionIds);
        Assert.Equal((3, 1, 1), (plan.Students, plan.NotFetched, plan.NoWork));
    }

    private static AiGrading Draft(Guid versionId) =>
        new(versionId, "model", "review", 80, 100, null, 1, [], [], "{}", [], DateTimeOffset.UtcNow);

    [Fact]
    public async Task Grade_SavesTheWholeAnswerAsADraft_WithTheScoreAsNumbers()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {\n}";
        _model.Reply =
            """
            { "review": "## Score: 86/100 (+5 bonus)", "score": 86, "maxScore": 100, "bonus": 5,
              "mistakes": [
                { "file": "Main.java", "startLine": 1, "endLine": 1, "severity": "Minor", "category": "Naming", "message": "Name." },
                { "file": null, "startLine": null, "endLine": null, "severity": "Style", "category": "Readability", "message": "Comments." }
              ] }
            """;

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var saved = Assert.Single(_gradings.Saved);
        Assert.Equal((GradingStatus.Draft, versionId), (saved.Status, saved.VersionId));
        Assert.Equal((86.0, 100.0, 5.0), (saved.Score!.Value, saved.MaxScore!.Value, saved.Bonus!.Value));
        Assert.Equal(_model.Reply, saved.RawOutput);
        Assert.Equal([0, 1], saved.Mistakes.Select(m => m.Position));
        Assert.Equal(saved.Id, result!.Id);
        Assert.Equal(86, result.Score);
        Assert.Equal(2, result.Mistakes.Count);
    }

    [Fact]
    public async Task Grade_GivesTheGraderTheCompileResult_BeforeTheLastLine_AndKeepsItWithTheDraft()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Zoo.java"] = "class Zoo { int n = \"x\"; }";
        _sandbox.Unavailable = null;
        _sandbox.Result = new SandboxResult
        {
            Steps = [new SandboxStepResult
            {
                Name = "compile",
                Outcome = SandboxStepOutcome.Failed,
                ExitCode = 1,
                Stdout = "",
                Stderr = "Zoo.java:1: error: incompatible types\n1 error\n",
                OutputTruncated = false,
                Duration = TimeSpan.Zero,
            }],
            Duration = TimeSpan.Zero,
        };

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var texts = _model.Parts!.OfType<TextPart>().Select(p => p.Text).ToList();
        Assert.StartsWith("<build_and_test_results>", texts[^2]);
        Assert.Contains("Result: it did NOT compile.", texts[^2]);
        Assert.Equal("Grade this submission against the instructions.", texts[^1]);
        var saved = Assert.Single(_gradings.Saved);
        Assert.Equal((BuildStatus.CompileFailed, "Zoo.java:1: error: incompatible types\n1 error"), (saved.BuildStatus, saved.BuildOutput));
    }

    [Fact]
    public async Task Grade_WithApprovedTests_GivesTheGraderEachCasesResult_BeforeTheLastLine()
    {
        _instructions.Store("Write a list.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "list.zip", "application/zip"));
        _storage.Code["MyList.java"] = "class MyList {}";
        var testSet = ApprovedTestSet();
        StoreRun(testSet, versionId, TestRunStatus.Completed,
            new TestCaseResult { CaseId = "T1", Outcome = TestOutcome.Passed },
            new TestCaseResult { CaseId = "T2", Outcome = TestOutcome.Failed, Message = "asText() ==> expected: <[5, 7]> but was: < [ 5 , 7 ] >" });

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var texts = _model.Parts!.OfType<TextPart>().Select(p => p.Text).ToList();
        var section = texts[^2];
        Assert.StartsWith("<automated_tests>\nTest set version 1, approved by the teacher; 1 of 2 cases passed.", section);
        Assert.Contains("R1: Adding puts the value last", section);
        Assert.Contains("T1 Add [R1]: passed\nT2 Format [R2]: FAILED\n  Steps: add(5); add(7); asText()\n  Expected: \"[5, 7]\"\n  Result: asText()", section);
        Assert.DoesNotContain(StudentName, section);
        Assert.Equal("Grade this submission against the instructions.", texts[^1]);
        var saved = Assert.Single(_gradings.Saved);
        Assert.Contains("Tests: version 1, 1 of 2 passed", saved.SentFiles);
        Assert.Equal(1, saved.TestsPassed);
        Assert.Equal(2, saved.TestsTotal);
        Assert.Equal("T2 Format: failed: asText() ==> expected: <[5, 7]> but was: < [ 5 , 7 ] >", saved.TestOutput);
        Assert.Single(_testRuns.All);
    }

    [Fact]
    public async Task Grade_WhenTheAdapterDidNotFit_LeavesTheTestsOut_AndSaysSoInWhatWasSent()
    {
        _instructions.Store("Write a list.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "list.zip", "application/zip"));
        _storage.Code["MyList.java"] = "class MyList {}";
        StoreRun(ApprovedTestSet(), versionId, TestRunStatus.HarnessFailed);

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_model.Parts!.OfType<TextPart>(), p => p.Text.Contains("<automated_tests>"));
        var saved = Assert.Single(_gradings.Saved);
        Assert.Contains("Tests: version 1 not used (the adapter did not fit this submission)", saved.SentFiles);
        Assert.Null(saved.TestsPassed);
        Assert.Equal("The tests were not used: the adapter did not fit this submission.", saved.TestOutput);
    }

    [Fact]
    public async Task Grade_WithOnlyADraftTestSet_GradesWithoutTests()
    {
        _instructions.Store("Write a list.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "list.zip", "application/zip"));
        _storage.Code["MyList.java"] = "class MyList {}";
        StoreRun(ApprovedTestSet(approve: false), versionId, TestRunStatus.Completed, new TestCaseResult { CaseId = "T1", Outcome = TestOutcome.Passed });

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_model.Parts!.OfType<TextPart>(), p => p.Text.Contains("<automated_tests>"));
        var saved = Assert.Single(_gradings.Saved);
        Assert.DoesNotContain(saved.SentFiles, s => s.StartsWith("Tests:"));
        Assert.Null(saved.TestsPassed);
        Assert.Null(saved.TestsTotal);
        Assert.Null(saved.TestOutput);
    }

    [Fact]
    public async Task Grade_WithApprovedTests_ButNoDocker_GradesWithoutTests()
    {
        _instructions.Store("Write a list.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "list.zip", "application/zip"));
        _storage.Code["MyList.java"] = "class MyList {}";
        ApprovedTestSet();

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_model.Parts!.OfType<TextPart>(), p => p.Text.Contains("<automated_tests>"));
        Assert.DoesNotContain(Assert.Single(_gradings.Saved).SentFiles, s => s.StartsWith("Tests:"));
        Assert.Equal(TestRunStatus.NotRun, Assert.Single(_testRuns.All).Status);
    }

    private TestSet ApprovedTestSet(bool approve = true)
    {
        var content = new TestSetContent
        {
            Requirements =
            [
                new TestRequirement { Id = "R1", Text = "Adding puts the value last", Testable = true },
                new TestRequirement { Id = "R2", Text = "asText lists the values as [a, b]", Testable = true },
            ],
            Interface = "public interface TextList { void add(int v); String asText(); }",
            Cases =
            [
                new TestCase { Id = "T1", Title = "Add", Category = TestCategory.Normal, RequirementIds = ["R1"], Steps = "add(5)\nsize()", Expected = "1" },
                new TestCase
                {
                    Id = "T2", Title = "Format", Category = TestCategory.Normal, RequirementIds = ["R2"], Steps = "add(5)\nadd(7)\nasText()",
                    Expected = "\"[5, 7]\"",
                },
            ],
            Code = new TestCode
            {
                InterfaceFile = "TextList.java",
                TestClass = "class AssignmentTests { }",
                StubAdapter = "class StudentAdapter { }",
                Status = TestCodeStatus.Compiled,
                Model = "model",
                CreatedAt = DateTimeOffset.UtcNow,
            },
        };
        var request = new GenerateTestsRequest
        {
            Style = TestStyle.ClassDesign, Categories = [TestCategory.Normal], Amount = TestAmount.AboutThreePerCategory, ReferenceFiles = [],
        };
        var testSet = new TestSet("course-1", "assignment-1", 1, TestStyle.ClassDesign, JsonSerializer.Serialize(request, TestDesignService.JsonOptions),
            JsonSerializer.Serialize(content, TestDesignService.JsonOptions), "model", DateTimeOffset.UtcNow);
        if (approve)
        {
            testSet.Approve();
        }

        _testSets.Add(testSet);
        return testSet;
    }

    private void StoreRun(TestSet testSet, Guid versionId, TestRunStatus status, params TestCaseResult[] results)
    {
        var details = new TestRunDetails { Results = results };
        _testRuns.Add(new TestRun(testSet.Id, testSet.Version, versionId, "course-1", "assignment-1", "student-1", status,
            "interface", "class StudentAdapter {}", "adapter-model", JsonSerializer.Serialize(details, TestDesignService.JsonOptions), null,
            DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Grade_WithoutTheSandbox_StillGrades_AndRecordsWhy()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Zoo.java"] = "class Zoo {}";

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_model.Parts!.OfType<TextPart>(), p => p.Text.Contains("<build_and_test_results>"));
        var saved = Assert.Single(_gradings.Saved);
        Assert.Equal((BuildStatus.Unavailable, "Docker is not running."), (saved.BuildStatus, saved.BuildOutput));
    }

    [Fact]
    public async Task GradeForEvaluation_SendsTheSamePrompt_UsesTheRunsModel_AndSavesNoDraft()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Zoo.java"] = "class Zoo {}";
        _model.Reply =
            """
            { "review": "R", "score": 70, "maxScore": 100, "bonus": null,
              "mistakes": [ { "file": "Zoo.java", "startLine": 1, "endLine": 1, "severity": "Minor", "category": "Naming", "message": "Name.", "points": 3 } ] }
            """;

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);
        var draftSystem = _model.System;
        var draftParts = _model.Parts!.OfType<TextPart>().Select(p => p.Text).ToList();
        _gradings.Saved.Clear();

        var result = await Service().GradeForEvaluationAsync(versionId, "claude-haiku-5-5", TestContext.Current.CancellationToken);

        Assert.Empty(_gradings.Saved);
        Assert.Equal(draftSystem, _model.System);
        Assert.Equal(draftParts, _model.Parts!.OfType<TextPart>().Select(p => p.Text));
        Assert.Equal(("claude-haiku-5-5", true), (_callContext.GradingModel, _callContext.Evaluation));
        Assert.Equal((70.0, 100.0), (result!.Score!.Value, result.MaxScore!.Value));
        Assert.Equal(("Zoo.java", 3.0), (Assert.Single(result.Mistakes).File, result.Mistakes[0].Points!.Value));
        Assert.Equal(BuildStatus.Unavailable, result.BuildStatus);
    }

    [Fact]
    public async Task TryModel_GradesWithTheChosenModel_AndSavesNothing()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Zoo.java"] = "class Zoo {}";
        _model.Reply =
            """
            { "review": "Tried.", "score": 64, "maxScore": 100, "bonus": null,
              "mistakes": [ { "file": "Zoo.java", "startLine": 1, "endLine": 1, "severity": "Minor", "category": "Naming", "message": "Name.", "points": 3 } ] }
            """;

        var tried = await Service().TryModelAsync(versionId, "claude-sonnet-5-5", TestContext.Current.CancellationToken);

        Assert.Empty(_gradings.Saved);
        Assert.Equal(("claude-sonnet-5-5", true, false), (_callContext.GradingModel, _callContext.TryOut, _callContext.Evaluation));
        Assert.Equal(("Tried.", 64.0), (tried!.Review, tried.Score!.Value));
        Assert.Equal("Zoo.java", Assert.Single(tried.Mistakes).File);
    }

    [Fact]
    public async Task TryModel_AnUnknownModel_IsRefusedBeforeAnyCall()
    {
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Service().TryModelAsync(versionId, "gpt-5", TestContext.Current.CancellationToken));
        Assert.Null(_model.System);
    }

    [Fact]
    public async Task Grade_GradingTwice_SavesTwoDrafts()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);
        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.Equal(2, _gradings.Saved.Count);
    }

    [Fact]
    public async Task Grade_SendsStoredInstructionsFirst_ThenCodeAndStudentFiles()
    {
        _instructions.Store(null,
            Stored("Homework 2.pdf", "application/pdf", [9, 9]),
            new InstructionsContent(ContentOrigin.Drive, "video-1", "demo.mp4", "video/mp4", "md5", 1000, null, ContentStatus.Unsupported));
        var versionId = _store.AddVersion(
            Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"),
            Content(ContentKind.Document, "report.pdf", "application/pdf"),
            Content(ContentKind.Document, "notes.docx", DocxType),
            Content(ContentKind.Other, "screen.mp4", "video/mp4"));
        _storage.Code["src/Zoo.java"] = "public class Zoo {\n}";
        _storage.Originals["report.pdf"] = [1, 2, 3];
        _storage.Originals["notes.docx"] = Encoding.UTF8.GetBytes("My report");

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("The review", result.Review);
        Assert.Equal(1, result.InstructionsVersion);

        // Instructions first (shared by the class), then the student's code, then the student's PDF.
        var files = _model.Parts!.OfType<FilePart>().ToList();
        Assert.Equal(["Homework 2.pdf", "report.pdf"], files.Select(f => f.Name));
        var instructionsAt = _model.Parts!.IndexOf(files[0]);
        var codeAt = _model.Parts!.FindIndex(p => p is TextPart t && t.Text.Contains("<submission>"));
        Assert.True(instructionsAt < codeAt);

        // The cache marker sits on the last instructions part only, so everything after it is the student's own.
        Assert.Equal([instructionsAt], _model.Parts!.Select((p, i) => (p, i)).Where(x => x.p.CacheAfter).Select(x => x.i));

        // Code goes as raw text with its path and line numbers, so the review can point at lines.
        var code = ((TextPart)_model.Parts![codeAt]).Text;
        Assert.Contains("<file path=\"src/Zoo.java\">", code);
        Assert.Contains("   1 | public class Zoo {", code);

        // Word documents go as text; what the model cannot read is reported, not silently dropped.
        Assert.Equal(
            ["Instructions: Homework 2.pdf", "Code: src/Zoo.java", "Student file: report.pdf", "Student file: notes.docx (as text)"],
            result.SentFiles);
        Assert.Contains(_model.Parts!, p => p is TextPart t && t.Text.Contains("<student_document name=\"notes.docx\">\nMy report"));
        Assert.Contains(result.SkippedFiles, s => s.Contains("demo.mp4"));
        Assert.Contains(result.SkippedFiles, s => s.Contains("screen.mp4"));
    }

    [Fact]
    public async Task Grade_ReturnsMistakes_WithFilesAndLinesCheckedAgainstTheSentCode()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["src/Zoo.java"] = "public class Zoo {\n    public int size;\n    void feed() {}\n}";
        _storage.Code["src/Main.java"] = "class Main {}";
        _model.Reply =
            """
            {
              "review": "## Score\n90/100",
              "mistakes": [
                { "file": "src/Zoo.java", "startLine": 2, "endLine": 2, "severity": "Major", "category": "Encapsulation", "message": " Field is public. ", "points": 5 },
                { "file": "Zoo.java", "startLine": 3, "endLine": 99, "severity": "Minor", "category": "Naming", "message": "Unclear name.", "points": -3 },
                { "file": "src/Zoo.java", "startLine": 40, "endLine": 41, "severity": "Style", "category": "Readability", "message": "Lines that do not exist." },
                { "file": "Other.java", "startLine": 1, "endLine": 1, "severity": "Major", "category": "Correctness", "message": "A file that was not sent." },
                { "file": null, "startLine": null, "endLine": null, "severity": "Major", "category": "MissingRequirement", "message": "Task 3 is missing." }
              ]
            }
            """;

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.Contains("\"enum\"", _model.Schema);
        Assert.Contains("\"points\"", _model.Schema);
        Assert.Equal("## Score\n90/100", result!.Review);
        Assert.Equal(
        [
            // As given, trimmed.
            new CodeMistake
            {
                File = "src/Zoo.java",
                StartLine = 2,
                EndLine = 2,
                Severity = MistakeSeverity.Major,
                Category = MistakeCategory.Encapsulation,
                Message = "Field is public.",
                Points = 5,
            },
            // The file name alone matches the one file with that name; the end line is kept inside the file (4 lines).
            new CodeMistake
            {
                File = "src/Zoo.java",
                StartLine = 3,
                EndLine = 4,
                Severity = MistakeSeverity.Minor,
                Category = MistakeCategory.Naming,
                Message = "Unclear name.",
                Points = 3,
            },
            // Lines outside the file are dropped, the file is kept.
            new CodeMistake
            {
                File = "src/Zoo.java",
                Severity = MistakeSeverity.Style,
                Category = MistakeCategory.Readability,
                Message = "Lines that do not exist.",
            },
            // A file that was not sent is dropped with its lines: the mistake stays, about the submission as a whole.
            new CodeMistake
            {
                Severity = MistakeSeverity.Major,
                Category = MistakeCategory.Correctness,
                Message = "A file that was not sent.",
            },
            new CodeMistake
            {
                Severity = MistakeSeverity.Major,
                Category = MistakeCategory.MissingRequirement,
                Message = "Task 3 is missing.",
            },
        ], result.Mistakes.Select(m => m with { Id = null }));
        Assert.All(result.Mistakes, m => Assert.NotNull(m.Id));
    }

    [Fact]
    public async Task Grade_ShowsAReplyThatIsNotTheExpectedJson_AsTheReview()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";
        _model.Reply = "Plain text review";

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.Equal("Plain text review", result!.Review);
        Assert.Empty(result.Mistakes);
    }

    [Fact]
    public async Task Grade_SendsStoredWordInstructionsAsText()
    {
        _instructions.Store(null, Stored("Homework_2.docx", DocxType, Encoding.UTF8.GetBytes("Task 1: Animal | 15")));
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.Equal(["Instructions: Homework_2.docx (as text)", "Code: Main.java"], result!.SentFiles);
        Assert.Contains(_model.Parts!, p => p is TextPart t
            && t.Text.Contains("<instructions_document name=\"Homework_2.docx\">\nTask 1: Animal | 15"));
    }

    [Fact]
    public async Task Grade_SendsThePicturesInWordInstructions_RightAfterTheirText()
    {
        // Instructions often paste the code as IDE screenshots; without them the model cannot check the drawings.
        _instructions.Store(null, Stored("Homework_1.docx", DocxType, Encoding.UTF8.GetBytes("Task 1\n[image 1]\nTask 2\n[image 2]")));
        _wordReader.Images.Add(new DocumentImage { Name = "image1.png", MediaType = "image/png", Content = [1] });
        _wordReader.Images.Add(new DocumentImage { Name = "image2.png", MediaType = "image/png", Content = [2] });
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "hw.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var parts = _model.Parts!;
        var instructionsAt = parts.FindIndex(p => p is TextPart t && t.Text.StartsWith("<instructions_document"));
        var codeAt = parts.FindIndex(p => p is TextPart t && t.Text.Contains("<submission>"));
        var images = parts.OfType<FilePart>().ToList();
        Assert.Equal(["Homework_1.docx [image 1]", "Homework_1.docx [image 2]"], images.Select(i => i.Name));
        Assert.All(images, image => Assert.InRange(parts.IndexOf(image), instructionsAt + 1, codeAt - 1));
        Assert.Contains(parts, p => p is TextPart { Text: "[image 2] in Homework_1.docx:" });
        Assert.Equal(["Instructions: Homework_1.docx (as text, 2 images)", "Code: Main.java"], result!.SentFiles);
    }

    [Fact]
    public async Task Grade_NeverSendsTheStudentsName()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var everything = _model.System + string.Concat(_model.Parts!.OfType<TextPart>().Select(t => t.Text));
        Assert.DoesNotContain(StudentName, everything);
    }

    [Fact]
    public async Task Grade_SkipsBinaryFilesInTheCode_ThatAreNotImages()
    {
        _instructions.Store("Write a zoo.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";
        _storage.Code["data.bin"] = "\0\u0001\u0002";

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        Assert.Equal(["Code: Main.java"], result!.SentFiles);
        Assert.Contains(result.SkippedFiles, s => s.StartsWith("data.bin"));
    }

    [Fact]
    public async Task Grade_SendsImagesFromTheArchive_AsImagesAfterTheCode()
    {
        // Homework often asks for drawings (stack and heap diagrams) zipped together with the code.
        _instructions.Store("Draw the stack and the heap.");
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "hw.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";
        _storage.Code["drawings/Task 1.png"] = "\0PNG";
        _storage.Code["drawings/Task 2.JPG"] = "\0JPG";

        var result = await Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken);

        var images = _model.Parts!.OfType<FilePart>().ToList();
        Assert.Equal([("drawings/Task 1.png", "image/png"), ("drawings/Task 2.JPG", "image/jpeg")],
            images.Select(i => (i.Name, i.MediaType)));
        var codeAt = _model.Parts!.FindIndex(p => p is TextPart t && t.Text.Contains("<submission>"));
        Assert.True(codeAt < _model.Parts!.IndexOf(images[0]));
        Assert.Contains(_model.Parts!, p => p is TextPart { Text: "Image in the student's submission: drawings/Task 1.png" });
        Assert.Equal(["Code: Main.java", "Image: drawings/Task 1.png", "Image: drawings/Task 2.JPG"], result!.SentFiles);
    }

    [Fact]
    public async Task Grade_AsksToFetchFirst_WhenNoInstructionsAreStored()
    {
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        var error = await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken));

        Assert.Contains("Fetch from Classroom", error.Message);
        Assert.Null(_model.Parts); // the model was never called
    }

    [Fact]
    public async Task Grade_Rejects_WhenTheStoredInstructionsHaveNothingReadable()
    {
        _instructions.Store(null,
            new InstructionsContent(ContentOrigin.Drive, "video-1", "demo.mp4", "video/mp4", "md5", 1000, null, ContentStatus.Unsupported));
        var versionId = _store.AddVersion(Content(ContentKind.CodeArchive, "zoo.zip", "application/zip"));
        _storage.Code["Main.java"] = "class Main {}";

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Service().GradeVersionAsync(versionId, TestContext.Current.CancellationToken));
        Assert.Null(_model.Parts);
    }

    [Fact]
    public async Task Grade_ReturnsNullForAnUnknownVersion()
    {
        var result = await Service().GradeVersionAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    private static VersionContent Content(ContentKind kind, string name, string mimeType) =>
        new(ContentOrigin.Drive, kind, $"drive-{name}", name, mimeType, "md5", null, 100, name, null, ContentStatus.Stored);

    // A stored instruction file; its bytes are registered with the fake storage by FakeInstructionsStore.Store.
    private InstructionsContent Stored(string name, string mimeType, byte[] bytes)
    {
        _storage.Originals[name] = bytes;
        return new InstructionsContent(ContentOrigin.Drive, $"drive-{name}", name, mimeType, "md5", bytes.Length, name, ContentStatus.Stored);
    }

    private sealed class FakeStore : ISubmissionStore
    {
        private readonly List<Submission> _submissions = [];

        public Guid AddVersion(params VersionContent[] contents) => AddVersionFor("assignment-1", "student-1", contents);

        public void AddWithoutWork(string assignmentId, string studentId, string state)
        {
            var submission = new Submission(SubmissionSource.GoogleClassroom, "course-1", assignmentId, studentId,
                StudentName, $"submission-{assignmentId}", "folder", DateTimeOffset.UtcNow);
            submission.RecordStatus(state, false, null, [], DateTimeOffset.UtcNow);
            _submissions.Add(submission);
        }

        public Guid AddVersionFor(string assignmentId, string studentId, params VersionContent[] contents)
        {
            var submission = new Submission(SubmissionSource.GoogleClassroom, "course-1", assignmentId, studentId,
                StudentName, "submission-1", "folder", DateTimeOffset.UtcNow);
            var version = submission.AddVersion(VersionStatus.Ready, null, "hash", "folder/v1", null, DateTimeOffset.UtcNow, contents);
            _submissions.Add(submission);
            return version.Id;
        }

        public Task<Submission?> FindByVersionAsync(Guid versionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_submissions.FirstOrDefault(s => s.Versions.Any(v => v.Id == versionId)));

        public Task<IReadOnlyList<Submission>> GetByAssignmentAsync(SubmissionSource source, string assignmentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Submission>>(_submissions.Where(s => s.AssignmentId == assignmentId).ToList());

        public Task<IReadOnlyList<Submission>> GetByCourseAsync(SubmissionSource source, string courseId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Submission>>(_submissions
                .Where(s => s.CourseId == courseId)
                .Select(s => new Submission(s.Source, s.CourseId, s.AssignmentId, s.StudentId, s.StudentName, s.ExternalSubmissionId,
                    s.StorageFolder, s.CreatedAt))
                .ToList());

        public Task<StoredFileLocation?> FindStoredFileAsync(Guid contentId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string?> FindVersionPathAsync(Guid versionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Add(Submission submission) => throw new NotSupportedException();

        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeInstructionsStore : IInstructionsStore
    {
        private AssignmentInstructions? _instructions;

        public void Store(string? description, params InstructionsContent[] contents)
        {
            _instructions = new AssignmentInstructions(SubmissionSource.GoogleClassroom, "course-1", "assignment-1",
                "instructions-folder", DateTimeOffset.UtcNow);
            _instructions.AddVersion("Homework 2", description, 100, "instructions-folder/v1", DateTimeOffset.UtcNow, contents);
        }

        public Task<AssignmentInstructions?> GetAsync(SubmissionSource source, string assignmentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_instructions?.AssignmentId == assignmentId ? _instructions : null);

        public void Add(AssignmentInstructions instructions) => throw new NotSupportedException();

        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeStorage : ISnapshotStorage
    {
        public Dictionary<string, string> Code { get; } = [];

        // Stored originals by name, for both instruction files and student files.
        public Dictionary<string, byte[]> Originals { get; } = [];

        public IReadOnlyList<CodeFile> ListCode(string versionPath) =>
            Code.OrderBy(c => c.Key).Select(c => new CodeFile { Path = c.Key, SizeBytes = Encoding.UTF8.GetByteCount(c.Value) }).ToList();

        public Stream? OpenCode(string versionPath, string relativePath) =>
            Code.TryGetValue(relativePath, out var text) ? new MemoryStream(Encoding.UTF8.GetBytes(text)) : null;

        public bool OriginalExists(string versionPath, string storedName) => throw new NotSupportedException();

        public Task RestoreOriginalAsync(string versionPath, string storedName, Func<Stream, Task> write, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Stream? OpenOriginal(string versionPath, string storedName) =>
            Originals.TryGetValue(storedName, out var bytes) ? new MemoryStream(bytes) : null;

        public string GetSubmissionFolder(string courseName, string assignmentTitle, string studentName, string studentId) =>
            throw new NotSupportedException();

        public string GetInstructionsFolder(string courseName, string assignmentTitle, string assignmentId) =>
            throw new NotSupportedException();

        public ISnapshotWriter BeginVersion(string submissionFolder, int versionNumber) => throw new NotSupportedException();

        public Task<CodeExtraction> ReExtractAsync(string versionPath, IReadOnlyList<ExtractableFile> files, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // Treats a .docx's bytes as its text and returns the configured images; the real format is tested in
    // WordDocumentReaderTests.
    private sealed class FakeWordReader : IDocumentReader
    {
        public List<DocumentImage> Images { get; } = [];

        public bool CanRead(string fileName, string? mediaType) => fileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase);

        public ReadDocument? Read(byte[] content) => new() { Text = Encoding.UTF8.GetString(content), Images = Images };
    }

    private sealed class FakeGradingStore : IGradingStore
    {
        public Task<IReadOnlyList<TeachingAssistant.Application.Models.DiscardedDraft>> GetDiscardedAsync(string? courseId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public List<AiGrading> Saved { get; } = [];

        public void Add(AiGrading grading) => Saved.Add(grading);

        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<AiGrading>> GetByVersionsAsync(IReadOnlyCollection<Guid> versionIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiGrading>>(Saved.Where(g => versionIds.Contains(g.VersionId)).ToList());

        public Task<AiGrading?> FindAsync(Guid gradingId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<GradingSummary>> GetSummariesAsync(
            SubmissionSource source, string courseId, string? assignmentId, string? studentId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingModel : ILanguageModel
    {
        public string? System { get; private set; }
        public List<TextPart>? SystemParts { get; private set; }
        public List<PromptPart>? Parts { get; private set; }

        public string? Schema { get; private set; }

        // What the model answers: structured output, as the real API returns it.
        public string Reply { get; set; } = """{ "review": "The review", "mistakes": [] }""";

        public string ModelId => "fake-model";

        public string GradingModelId => "fake-grading-model";


        public string AdapterModelId => "adapter-model";

        public Task<LanguageModelReply> AnalyzeAsync(
            string systemPrompt, IReadOnlyList<PromptPart> parts, string outputSchema, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<LanguageModelReply> WriteAdapterAsync(

            string systemPrompt, IReadOnlyList<PromptPart> parts, string outputSchema, CancellationToken cancellationToken = default) =>

            throw new NotSupportedException();


        public Task<LanguageModelReply> DesignTestsAsync(
            string systemPrompt, IReadOnlyList<PromptPart> parts, string outputSchema, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<LanguageModelReply> GradeAsync(
            IReadOnlyList<TextPart> system, IReadOnlyList<PromptPart> parts, string outputSchema, string? model, CancellationToken cancellationToken = default)
        {
            SystemParts = system.ToList();
            System = string.Join("\n\n", system.Select(p => p.Text));
            Parts = parts.ToList();
            Schema = outputSchema;
            return Task.FromResult(new LanguageModelReply { Model = "fake-grader", Text = Reply });
        }

        public Task<LanguageModelReply> CompleteAsync(string prompt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<LanguageModelReply> ChatAsync(
            string systemPrompt, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AgentReply> RunAgentAsync(
            string systemPrompt, IReadOnlyList<AgentEntry> history, IReadOnlyList<object> tools, AgentRunHooks? hooks = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
