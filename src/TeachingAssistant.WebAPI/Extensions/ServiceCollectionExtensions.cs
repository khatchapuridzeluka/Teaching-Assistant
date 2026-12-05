using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json.Serialization;
using Anthropic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Serilog;
using TeachingAssistant.Application.Interfaces;
using TeachingAssistant.Application.Interfaces.Services;
using TeachingAssistant.Application.Jobs;
using TeachingAssistant.Application.Models;
using TeachingAssistant.Application.Services;
using TeachingAssistant.Application.Tools;
using TeachingAssistant.Infrastructure.Documents;
using TeachingAssistant.Infrastructure.GitHub;
using TeachingAssistant.Infrastructure.Sandbox;
using TeachingAssistant.Infrastructure.Google;
using TeachingAssistant.Infrastructure.Jobs;
using TeachingAssistant.Infrastructure.LanguageModel;
using TeachingAssistant.Infrastructure.Persistence;
using TeachingAssistant.Infrastructure.Storage;
using TeachingAssistant.WebAPI.Authentication;
using TeachingAssistant.WebAPI.ExceptionHandling;
using TeachingAssistant.WebAPI.Jobs;

namespace TeachingAssistant.WebAPI.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddControllers()
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddSerilogLogging(configuration);
        services.AddErrorHandling();
        services.AddTeacherAuthentication(configuration);
        services.AddSwagger();
        services.AddApplicationServices();
        services.AddLanguageModel(configuration);
        services.AddGoogle(configuration);
        services.AddGitHub(configuration);
        services.AddSandbox(configuration);
        services.AddPersistence(configuration);
        services.AddJobs(configuration);

        return services;
    }

    public static IServiceCollection AddTeacherAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TeacherAccessOptions>(configuration.GetSection(TeacherAccessOptions.SectionName));

        var dataProtection = services.AddDataProtection();
        var keysFolder = configuration["DataProtection:KeysFolder"];
        if (!string.IsNullOrWhiteSpace(keysFolder))
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysFolder));
        }

        var authentication = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = TeacherAuthentication.SessionCookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromDays(7);
                options.SlidingExpiration = true;
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                options.Events.OnValidatePrincipal = async context =>
                {
                    var access = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<TeacherAccessOptions>>().CurrentValue;
                    if (!access.IsAllowed(context.Principal))
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }
                };
            });

        if (configuration["Google:ClientId"] is { Length: > 0 } clientId
            && configuration["Google:ClientSecret"] is { Length: > 0 } clientSecret)
        {
            authentication.AddOAuth(TeacherAuthentication.GoogleScheme, options =>
            {
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.CallbackPath = TeacherAuthentication.CallbackPath;
                options.AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
                options.TokenEndpoint = "https://oauth2.googleapis.com/token";
                options.UserInformationEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";
                options.UsePkce = true;
                options.SaveTokens = false;
                options.Scope.Add("openid");
                options.Scope.Add("email");
                options.Scope.Add("profile");
                options.ClaimActions.MapJsonKey(ClaimTypes.NameIdentifier, "sub");
                options.ClaimActions.MapJsonKey(ClaimTypes.Email, "email");
                options.ClaimActions.MapJsonKey(TeacherAuthentication.EmailVerifiedClaim, "email_verified");
                options.ClaimActions.MapJsonKey(ClaimTypes.Name, "name");
                options.ClaimActions.MapJsonKey(TeacherAuthentication.PictureClaim, "picture");
                options.Events.OnCreatingTicket = async context =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                    using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                    response.EnsureSuccessStatusCode();
                    using var user = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
                    context.RunClaimActions(user.RootElement);
                };
                options.Events.OnTicketReceived = context =>
                {
                    var access = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<TeacherAccessOptions>>().CurrentValue;
                    if (!access.IsAllowed(context.Principal))
                    {
                        context.Response.Redirect($"{TeacherAuthentication.SignInPage}?error=not-allowed");
                        context.HandleResponse();
                    }

                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.Response.Redirect($"{TeacherAuthentication.SignInPage}?error=failed");
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        }

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        return services;
    }

    public static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<AppDbContext>(options => options
            .UseNpgsql(configuration.GetConnectionString("Postgres"))
            .UseSnakeCaseNamingConvention());
        services.AddScoped<ISubmissionStore, SubmissionStore>();
        services.AddScoped<IInstructionsStore, InstructionsStore>();
        services.AddScoped<IStudentStore, StudentStore>();
        services.AddScoped<ICourseAssignmentStore, CourseAssignmentStore>();
        services.AddScoped<IGradingStore, GradingStore>();
        services.AddScoped<IJobStore, JobStore>();
        services.AddScoped<IAgentChatStore, AgentChatStore>();
        services.AddScoped<IReviewQueueStore, ReviewQueueStore>();
        services.AddScoped<IGradingReportStore, GradingReportStore>();
        services.AddScoped<IStudentMistakeStore, StudentMistakeStore>();
        services.AddScoped<IStudentStrengthStore, StudentStrengthStore>();
        services.AddScoped<IStudentAnalysisStore, StudentAnalysisStore>();
        services.AddScoped<IModelCallStore, ModelCallStore>();
        services.AddScoped<IMistakeAnalysisStore, MistakeAnalysisStore>();
        services.AddScoped<ITestSetStore, TestSetStore>();
        services.AddScoped<ITestRunStore, TestRunStore>();
        services.AddScoped<IGradingPrincipleStore, GradingPrincipleStore>();
        services.AddScoped<ICourseGuidanceStore, CourseGuidanceStore>();
        services.AddScoped<IPolicyRuleStore, PolicyRuleStore>();
        services.AddScoped<IAssignmentNoteStore, AssignmentNoteStore>();
        services.AddScoped<IEvaluationRunStore, EvaluationRunStore>();

        services.Configure<StorageOptions>(configuration.GetSection(StorageOptions.SectionName));
        services.AddSingleton<ISnapshotStorage, FileSystemSnapshotStorage>();
        services.AddSingleton<IStudentPhotoStorage, FileSystemPhotoStorage>();
        services.AddSingleton<IDocumentReader, WordDocumentReader>();
        services.AddSingleton<IGradingDocumentRenderer, QuestPdfGradingRenderer>();

        return services;
    }

    public static IServiceCollection AddSerilogLogging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSerilog((sp, logger) => logger
            .ReadFrom.Configuration(configuration)
            .ReadFrom.Services(sp)
            .Enrich.FromLogContext());

        return services;
    }

    public static IServiceCollection AddErrorHandling(this IServiceCollection services)
    {
        services.AddProblemDetails();
        services.AddExceptionHandler<ApplicationExceptionHandler>();

        return services;
    }

    public static IServiceCollection AddSwagger(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Teaching Assistant API", Version = "v1" });
            options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, "TeachingAssistant.WebAPI.xml"));
            options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, "TeachingAssistant.Application.xml"));

            options.SupportNonNullableReferenceTypes();
            options.NonNullableReferenceTypesAsRequired();
        });

        return services;
    }

    public static IServiceCollection AddJobs(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<JobOptions>(configuration.GetSection(JobOptions.SectionName));
        services.AddSingleton<JobSignal>();
        services.AddSingleton<IJobSignal>(sp => sp.GetRequiredService<JobSignal>());
        services.AddHostedService<JobWorker>();

        return services;
    }

    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IModelHealthService, ModelHealthService>();
        services.AddScoped<ICourseService, CourseService>();
        services.AddScoped<IAssignmentService, AssignmentService>();
        services.AddScoped<ISubmissionService, SubmissionService>();
        services.AddScoped<ISubmissionFetchService, SubmissionFetchService>();
        services.AddScoped<IInstructionsFetchService, InstructionsFetchService>();
        services.AddScoped<IInstructionsService, InstructionsService>();
        services.AddScoped<IStoredSubmissionService, StoredSubmissionService>();
        services.AddScoped<ClassroomTools>();
        services.AddScoped<StudentTools>();
        services.AddScoped<AgentTools>();
        services.AddScoped<GradingTools>();
        services.AddScoped<StudentAnalysisTools>();
        services.AddScoped<TestTools>();
        services.AddScoped<ResultTools>();
        services.AddScoped<LookupTools>();
        services.AddScoped<AgentRunContext>();
        services.AddScoped<JobReporter>();
        services.AddScoped<IAgentRunWaker, AgentRunWaker>();
        services.AddScoped<IAgentChatService, AgentChatService>();
        services.AddScoped<IAgentRunService, AgentRunService>();
        services.AddScoped<IGradingService, GradingService>();
        services.AddScoped<IGradingDraftService, GradingDraftService>();
        services.AddScoped<IGradingExportService, GradingExportService>();
        services.AddScoped<IReviewQueueService, ReviewQueueService>();
        services.AddScoped<IGradingReportService, GradingReportService>();
        services.AddScoped<StudentRecordCollector>();
        services.AddScoped<IStudentMistakeService, StudentMistakeService>();
        services.AddScoped<IStudentStrengthService, StudentStrengthService>();
        services.AddScoped<IStudentAnalysisService, StudentAnalysisService>();
        services.AddScoped<IStudentOverviewService, StudentOverviewService>();
        services.AddScoped<IGradingGuidanceService, GradingGuidanceService>();
        services.AddScoped<IEvaluationService, EvaluationService>();
        services.AddScoped<IEvaluationRunService, EvaluationRunService>();
        services.AddScoped<JavaBuildCheck>();
        services.AddScoped<IAssignmentNoteService, AssignmentNoteService>();
        services.AddScoped<IModelUsageService, ModelUsageService>();
        services.AddScoped<IMistakeAnalysisService, MistakeAnalysisService>();
        services.AddScoped<ITestDesignService, TestDesignService>();
        services.AddScoped<ITestCodeService, TestCodeService>();
        services.AddScoped<TestRunner>();
        services.AddScoped<ITestRunService, TestRunService>();
        services.AddScoped<IJobService, JobService>();
        services.AddScoped<IJobProcessor, JobProcessor>();
        services.AddScoped<IJobHandler, GradeVersionJobHandler>();
        services.AddScoped<IJobHandler, AnalyzeMistakesJobHandler>();
        services.AddScoped<IJobHandler, GenerateTestsJobHandler>();
        services.AddScoped<IJobHandler, GenerateTestCodeJobHandler>();
        services.AddScoped<IJobHandler, RunTestsJobHandler>();
        services.AddScoped<IJobHandler, AnalyzeStudentJobHandler>();
        services.AddScoped<IJobHandler, FetchStudentWorkJobHandler>();
        services.AddScoped<IJobHandler, AgentRunJobHandler>();
        services.AddScoped<IJobHandler, EvaluationGradeJobHandler>();
        services.AddScoped<ICourseSyncService, CourseSyncService>();
        services.AddScoped<IStudentService, StudentService>();
        services.AddScoped<IGradebookService, GradebookService>();

        return services;
    }

    public static IServiceCollection AddLanguageModel(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AnthropicOptions>(configuration.GetSection(AnthropicOptions.SectionName));
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AnthropicOptions>>().Value;
            return string.IsNullOrWhiteSpace(options.ApiKey)
                ? new AnthropicClient()
                : new AnthropicClient { ApiKey = options.ApiKey };
        });
        services.AddSingleton<ClaudeLanguageModel>();
        services.AddScoped<ModelCallContext>();
        services.AddScoped<ILanguageModel>(sp => new RecordingLanguageModel(
            sp.GetRequiredService<ClaudeLanguageModel>(),
            sp.GetRequiredService<IModelCallStore>(),
            sp.GetRequiredService<ModelCallContext>(),
            sp.GetRequiredService<TimeProvider>()));

        return services;
    }

    public static IServiceCollection AddGitHub(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GitHubOptions>(configuration.GetSection(GitHubOptions.SectionName));
        services.AddHttpClient<IRepositorySource, GitHubRepositorySource>(client => client.Timeout = TimeSpan.FromMinutes(5));

        return services;
    }

    public static IServiceCollection AddSandbox(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SandboxOptions>(configuration.GetSection(SandboxOptions.SectionName));
        services.AddSingleton<ISandboxRunner, DockerSandboxRunner>();

        return services;
    }

    public static IServiceCollection AddGoogle(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GoogleOptions>(configuration.GetSection(GoogleOptions.SectionName));
        services.AddSingleton<GoogleAuthorization>();
        services.AddSingleton<IGoogleConnectionService, GoogleConnectionService>();
        services.AddSingleton<ISubmissionSource, GoogleClassroomSource>();
        services.AddSingleton<IRemoteFileSource, GoogleDriveFileSource>();
        services.AddHttpClient<IStudentPhotoSource, GooglePhotoSource>(client => client.Timeout = TimeSpan.FromSeconds(15));

        return services;
    }
}
