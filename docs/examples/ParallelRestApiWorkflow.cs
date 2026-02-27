using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using VibeWorkflow.Core;
using VibeWorkflow.Core.Builders;
using VibeWorkflow.Core.Handlers;

namespace VibeWorkflow.Examples;

/// <summary>
/// Example: Parallel REST API calls with conditional processing and retries
/// 
/// Workflow:
/// 1. Two parallel API calls:
///    - GET user info (returns { first, last, zip })
///    - GET valid zip codes (returns string[])
/// 2. If user's zip is in valid list:
///    - POST to endpoint with user data (retry up to 3 times)
/// 3. Success if all steps succeed, otherwise fail with error
/// </summary>
public class ParallelRestApiWorkflow
{
    private readonly HttpClient _httpClient;
    private readonly IWorkflowEngine _engine;

    public ParallelRestApiWorkflow(HttpClient httpClient, IWorkflowEngine engine)
    {
        _httpClient = httpClient;
        _engine = engine;
    }

    /// <summary>
    /// Build the workflow definition using fluent builder API
    /// </summary>
    public WorkflowNet BuildWorkflow()
    {
        var builder = new WorkflowBuilder("parallel-api-workflow", "Parallel REST API Workflow");

        // Define workflow structure
        builder
            // Start place
            .AddSourcePlace("start")
            
            // Parallel split: fire both API calls simultaneously
            .AddTransition<AutomaticTransition, FetchUserInfoHandler>("fetch-user-info", 
                new FetchUserInfoHandler(_httpClient))
            .AddTransition<AutomaticTransition, FetchValidZipCodesHandler>("fetch-zip-codes",
                new FetchValidZipCodesHandler(_httpClient))
            
            // Places to collect results
            .AddPlace<NormalPlace>("user-info-fetched")
            .AddPlace<NormalPlace>("zip-codes-fetched")
            
            // Synchronization transition: wait for both results
            .AddTransition<AutomaticTransition, ValidateZipCodeHandler>("validate-zip",
                new ValidateZipCodeHandler())
            
            // Conditional places
            .AddPlace<NormalPlace>("zip-valid")
            .AddPlace<NormalPlace>("zip-invalid")
            
            // Submit if valid (with retries)
            .AddTransition<AutomaticTransition, SubmitUserDataHandler>("submit-data",
                new SubmitUserDataHandler(_httpClient, maxRetries: 3))
            
            // End places
            .AddSinkPlace("success")
            .AddSinkPlace("failed")
            
            // Define arcs (workflow flow)
            .AddArc<NormalArc>("start", "fetch-user-info", 1, null)
            .AddArc<NormalArc>("start", "fetch-zip-codes", 1, null)
            
            .AddArc<NormalArc>("fetch-user-info", "user-info-fetched", 1, null)
            .AddArc<NormalArc>("fetch-zip-codes", "zip-codes-fetched", 1, null)
            
            .AddArc<NormalArc>("user-info-fetched", "validate-zip", 1, null)
            .AddArc<NormalArc>("zip-codes-fetched", "validate-zip", 1, null)
            
            .AddArc<NormalArc>("validate-zip", "zip-valid", 1, "context.Variables['zipIsValid'] == true")
            .AddArc<NormalArc>("validate-zip", "zip-invalid", 1, "context.Variables['zipIsValid'] == false")
            
            .AddArc<NormalArc>("zip-valid", "submit-data", 1, null)
            
            .AddArc<NormalArc>("submit-data", "success", 1, null)
            .AddArc<NormalArc>("zip-invalid", "failed", 1, null)
            
            .WithSource("start")
            .WithSink("success");

        return builder.Build();
    }

    /// <summary>
    /// Alternative: High-level fluent API (more readable for this pattern)
    /// </summary>
    public WorkflowNet BuildWorkflowHighLevel()
    {
        var builder = new WorkflowBuilder("parallel-api-workflow", "Parallel REST API Workflow");

        builder
            .Start("start")
            
            // Parallel execution
            .Parallel(parallel => parallel
                .Branch("fetch-user", branch => branch
                    .AddStep<AutomaticTransition, FetchUserInfoHandler>("fetch-user-info",
                        new FetchUserInfoHandler(_httpClient)))
                .Branch("fetch-zips", branch => branch
                    .AddStep<AutomaticTransition, FetchValidZipCodesHandler>("fetch-zip-codes",
                        new FetchValidZipCodesHandler(_httpClient)))
            )
            
            // After parallel join, validate
            .AddStep<AutomaticTransition, ValidateZipCodeHandler>("validate-zip",
                new ValidateZipCodeHandler())
            
            // Conditional routing
            .Decision(decision => decision
                .When("context.Variables['zipIsValid'] == true", branch => branch
                    .AddStep<AutomaticTransition, SubmitUserDataHandler>("submit-data",
                        new SubmitUserDataHandler(_httpClient, maxRetries: 3))
                    .GoTo("success"))
                .Otherwise(branch => branch
                    .GoTo("failed"))
            )
            
            .End("success");

        return builder.Build();
    }

    /// <summary>
    /// Execute the workflow
    /// </summary>
    public async Task<WorkflowResult> ExecuteAsync(string userId)
    {
        var workflow = BuildWorkflow();
        
        // Create initial context
        var context = new WorkflowContext();
        context.SetVariable("userId", userId);
        
        // Create and start workflow instance
        var instance = _engine.CreateInstance(workflow, context);
        await _engine.StartAsync(instance.Id);
        
        // Wait for completion (in real scenarios, this would be async/event-driven)
        WorkflowInstance current = instance;
        while (!current.IsCompleted() && !current.IsFailed())
        {
            var result = await _engine.ExecuteStepAsync(current.Id);
            if (!result.Success)
            {
                return new WorkflowResult 
                { 
                    Success = false, 
                    Error = result.ErrorMessage 
                };
            }
            
            current = await _engine.GetInstanceAsync(current.Id);
        }
        
        return new WorkflowResult 
        { 
            Success = current.IsCompleted(),
            Error = current.IsFailed() ? current.Context.GetVariable<string>("error") : null
        };
    }
}

// ========================================
// Transition Handlers (Business Logic)
// ========================================

/// <summary>
/// Fetch user info from REST API
/// </summary>
public class FetchUserInfoHandler : TransitionHandlerBase
{
    private readonly HttpClient _httpClient;

    public FetchUserInfoHandler(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context)
    {
        try
        {
            var userId = context.GetVariable<string>("userId");
            var response = await _httpClient.GetAsync($"https://api.example.com/users/{userId}");
            
            if (!response.IsSuccessStatusCode)
            {
                return TransitionResult.Failure(
                    $"Failed to fetch user info: {response.StatusCode}");
            }
            
            var json = await response.Content.ReadAsStringAsync();
            var userInfo = JsonSerializer.Deserialize<UserInfo>(json);
            
            context.SetVariable("firstName", userInfo.First);
            context.SetVariable("lastName", userInfo.Last);
            context.SetVariable("zipCode", userInfo.Zip);
            
            return TransitionResult.Success();
        }
        catch (Exception ex)
        {
            return TransitionResult.Failure($"Error fetching user info: {ex.Message}", ex);
        }
    }

    protected override async Task OnCompensateAsync(WorkflowContext context)
    {
        // No compensation needed for GET request
        await Task.CompletedTask;
    }
}

/// <summary>
/// Fetch valid zip codes from REST API
/// </summary>
public class FetchValidZipCodesHandler : TransitionHandlerBase
{
    private readonly HttpClient _httpClient;

    public FetchValidZipCodesHandler(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context)
    {
        try
        {
            var response = await _httpClient.GetAsync("https://api.example.com/valid-zip-codes");
            
            if (!response.IsSuccessStatusCode)
            {
                return TransitionResult.Failure(
                    $"Failed to fetch zip codes: {response.StatusCode}");
            }
            
            var json = await response.Content.ReadAsStringAsync();
            var zipCodes = JsonSerializer.Deserialize<string[]>(json);
            
            context.SetVariable("validZipCodes", zipCodes);
            
            return TransitionResult.Success();
        }
        catch (Exception ex)
        {
            return TransitionResult.Failure($"Error fetching zip codes: {ex.Message}", ex);
        }
    }

    protected override async Task OnCompensateAsync(WorkflowContext context)
    {
        // No compensation needed for GET request
        await Task.CompletedTask;
    }
}

/// <summary>
/// Validate if user's zip code is in the valid list
/// </summary>
public class ValidateZipCodeHandler : TransitionHandlerBase
{
    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context)
    {
        await Task.CompletedTask; // Synchronous logic, but keeping async signature
        
        var userZip = context.GetVariable<string>("zipCode");
        var validZips = context.GetVariable<string[]>("validZipCodes");
        
        bool isValid = validZips.Contains(userZip);
        context.SetVariable("zipIsValid", isValid);
        
        if (!isValid)
        {
            context.SetVariable("error", $"Zip code {userZip} is not in the valid list");
        }
        
        return TransitionResult.Success();
    }
}

/// <summary>
/// Submit user data to endpoint with retry logic
/// </summary>
public class SubmitUserDataHandler : TransitionHandlerBase
{
    private readonly HttpClient _httpClient;
    private readonly int _maxRetries;

    public SubmitUserDataHandler(HttpClient httpClient, int maxRetries = 3)
    {
        _httpClient = httpClient;
        _maxRetries = maxRetries;
    }

    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context)
    {
        var firstName = context.GetVariable<string>("firstName");
        var lastName = context.GetVariable<string>("lastName");
        var zipCode = context.GetVariable<string>("zipCode");
        
        var payload = new
        {
            first = firstName,
            last = lastName,
            zip = zipCode
        };
        
        var json = JsonSerializer.Serialize(payload);
        
        // Retry logic
        for (int attempt = 1; attempt <= _maxRetries; attempt++)
        {
            try
            {
                var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync("https://api.example.com/submit", content);
                
                if (response.IsSuccessStatusCode)
                {
                    context.SetVariable("submissionId", await response.Content.ReadAsStringAsync());
                    return TransitionResult.Success();
                }
                
                // If not last attempt, continue to retry
                if (attempt < _maxRetries)
                {
                    Logger?.LogWarning($"Attempt {attempt} failed with {response.StatusCode}, retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt))); // Exponential backoff
                    continue;
                }
                
                // Last attempt failed
                return TransitionResult.Failure(
                    $"Failed to submit data after {_maxRetries} attempts. Last status: {response.StatusCode}");
            }
            catch (Exception ex)
            {
                if (attempt < _maxRetries)
                {
                    Logger?.LogWarning($"Attempt {attempt} threw exception, retrying...", ex);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                    continue;
                }
                
                return TransitionResult.Failure(
                    $"Failed to submit data after {_maxRetries} attempts: {ex.Message}", ex);
            }
        }
        
        return TransitionResult.Failure("Unexpected retry loop exit");
    }

    protected override async Task OnCompensateAsync(WorkflowContext context)
    {
        // Compensate by sending DELETE request to remove submitted data
        if (context.TryGetVariable<string>("submissionId", out var submissionId))
        {
            try
            {
                await _httpClient.DeleteAsync($"https://api.example.com/submit/{submissionId}");
                Logger?.LogInformation($"Compensated submission {submissionId}");
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, $"Failed to compensate submission {submissionId}");
            }
        }
    }
}

// ========================================
// Data Models
// ========================================

public record UserInfo
{
    public string First { get; init; }
    public string Last { get; init; }
    public string Zip { get; init; }
}

public record WorkflowResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
}

// ========================================
// Usage Example
// ========================================

public class Program
{
    public static async Task Main(string[] args)
    {
        var httpClient = new HttpClient();
        var engine = new WorkflowEngine(/* dependencies */);
        
        var workflow = new ParallelRestApiWorkflow(httpClient, engine);
        var result = await workflow.ExecuteAsync("user-123");
        
        if (result.Success)
        {
            Console.WriteLine("Workflow completed successfully!");
        }
        else
        {
            Console.WriteLine($"Workflow failed: {result.Error}");
        }
    }
}
