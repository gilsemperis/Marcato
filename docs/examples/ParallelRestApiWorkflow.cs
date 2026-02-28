using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace VibeWorkflow.Examples;

/// <summary>
/// Example: Parallel REST API calls with conditional processing
/// 
/// Workflow:
/// 1. Fetch user ID from initial data
/// 2. Two parallel API calls:
///    - GET user info (returns { firstName, lastName, zipCode })
///    - GET valid zip codes (returns string[])
/// 3. Join: Validate if user's zip is in valid list
/// 4. Decision:
///    - If valid: Submit user data to processing endpoint
///    - If invalid: Log error and end
/// </summary>

// ===== Activity Definitions =====

public class FetchUserInfoActivity : Activity
{
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;

    public FetchUserInfoActivity(HttpClient httpClient, string apiBaseUrl)
    {
        _httpClient = httpClient;
        _apiBaseUrl = apiBaseUrl;
    }

    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var userId = token.Data.TryGetValue("userId", out var id) ? id.ToString() : "unknown";

        Log($"Fetching user info for userId: {userId}");

        try
        {
            var response = await _httpClient.GetStringAsync($"{_apiBaseUrl}/users/{userId}");
            var userInfo = JsonSerializer.Deserialize<Dictionary<string, object>>(response);

            var result = new TokenData();
            result.SetValue("userId", userId);
            result.SetValue("firstName", userInfo?["firstName"]?.ToString() ?? "");
            result.SetValue("lastName", userInfo?["lastName"]?.ToString() ?? "");
            result.SetValue("zipCode", userInfo?["zipCode"]?.ToString() ?? "");
            
            Log($"User info fetched: {result.GetValue<string>("firstName")} {result.GetValue<string>("lastName")}");
            return result;
        }
        catch (Exception ex)
        {
            Log($"ERROR: Failed to fetch user info: {ex.Message}");
            throw;
        }
    }
}

public class FetchValidZipCodesActivity : Activity
{
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;

    public FetchValidZipCodesActivity(HttpClient httpClient, string apiBaseUrl)
    {
        _httpClient = httpClient;
        _apiBaseUrl = apiBaseUrl;
    }

    public override async Task<TokenData> Execute()
    {
        Log("Fetching valid zip codes");

        try
        {
            var response = await _httpClient.GetStringAsync($"{_apiBaseUrl}/valid-zipcodes");
            var zipCodes = JsonSerializer.Deserialize<string[]>(response) ?? Array.Empty<string>();

            var result = new TokenData();
            result.SetValue("validZipCodes", zipCodes);
            
            Log($"Valid zip codes fetched: {zipCodes.Length} codes");
            return result;
        }
        catch (Exception ex)
        {
            Log($"ERROR: Failed to fetch zip codes: {ex.Message}");
            throw;
        }
    }
}

public class ValidateZipCodeActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        
        var zipCode = token.Data.TryGetValue("zipCode", out var zip) ? zip?.ToString() : null;
        var validZipCodes = token.Data.TryGetValue("validZipCodes", out var codes) 
            ? codes as string[] ?? Array.Empty<string>()
            : Array.Empty<string>();

        var isValid = !string.IsNullOrEmpty(zipCode) && validZipCodes.Contains(zipCode);

        Log($"Validating zip code '{zipCode}': {(isValid ? "VALID" : "INVALID")}");

        var result = new TokenData();
        // Copy all existing data
        foreach (var key in token.Data.Keys)
            result.SetValue(key, token.Data[key]);
        
        result.SetValue("zipIsValid", isValid);
        
        return await Task.FromResult(result);
    }
}

public class SubmitUserDataActivity : Activity
{
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;
    private readonly int _maxRetries;

    public SubmitUserDataActivity(HttpClient httpClient, string apiBaseUrl, int maxRetries = 3)
    {
        _httpClient = httpClient;
        _apiBaseUrl = apiBaseUrl;
        _maxRetries = maxRetries;
    }

    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        
        var userData = new Dictionary<string, object>
        {
            ["userId"] = token.Data.TryGetValue("userId", out var id) ? id : "",
            ["firstName"] = token.Data.TryGetValue("firstName", out var fn) ? fn : "",
            ["lastName"] = token.Data.TryGetValue("lastName", out var ln) ? ln : "",
            ["zipCode"] = token.Data.TryGetValue("zipCode", out var zc) ? zc : ""
        };

        Log($"Submitting user data for {userData["firstName"]} {userData["lastName"]}");

        Exception? lastException = null;
        for (int attempt = 1; attempt <= _maxRetries; attempt++)
        {
            try
            {
                var json = JsonSerializer.Serialize(userData);
                var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync($"{_apiBaseUrl}/submit", content);
                response.EnsureSuccessStatusCode();

                Log($"User data submitted successfully on attempt {attempt}");
                
                var result = new TokenData();
                foreach (var key in token.Data.Keys)
                    result.SetValue(key, token.Data[key]);
                result.SetValue("submitted", true);
                result.SetValue("attempts", attempt);
                
                return result;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Log($"Attempt {attempt}/{_maxRetries} failed: {ex.Message}");
                
                if (attempt < _maxRetries)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt))); // Exponential backoff
                }
            }
        }

        Log($"ERROR: All {_maxRetries} attempts failed");
        throw new InvalidOperationException($"Failed to submit user data after {_maxRetries} attempts", lastException);
    }
}

public class LogErrorActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var zipCode = token.Data.TryGetValue("zipCode", out var zip) ? zip?.ToString() : "unknown";
        
        Log($"User zip code '{zipCode}' is not in valid list - workflow terminated");
        
        var result = new TokenData();
        foreach (var key in token.Data.Keys)
            result.SetValue(key, token.Data[key]);
        result.SetValue("error", "Invalid zip code");
        
        return await Task.FromResult(result);
    }
}

// ===== Workflow Definition =====

public class ParallelRestApiWorkflow
{
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;

    public ParallelRestApiWorkflow(HttpClient httpClient, string apiBaseUrl = "https://api.example.com")
    {
        _httpClient = httpClient;
        _apiBaseUrl = apiBaseUrl;
    }

    /// <summary>
    /// Build the workflow using ActivityWorkflowBuilder
    /// </summary>
    public WorkflowNet BuildWorkflow()
    {
        return new ActivityWorkflowBuilder("parallel-api-workflow")
            .Start()
            
            // Parallel fork: fetch user info and valid zip codes simultaneously
            .Fork(fork => fork
                .Branch(userBranch => userBranch
                    .Activity(new FetchUserInfoActivity(_httpClient, _apiBaseUrl)))
                .Branch(zipBranch => zipBranch
                    .Activity(new FetchValidZipCodesActivity(_httpClient, _apiBaseUrl)))
            )
            
            // Join results and validate
            .Activity(new ValidateZipCodeActivity())
            
            // Decision: valid zip or invalid zip
            .Decision("check-zip-valid", decision => decision
                .Then(ctx => ctx.TryGetValue("zipIsValid", out object? valid) && valid is bool b && b,
                    validBranch => validBranch
                        .Activity(new SubmitUserDataActivity(_httpClient, _apiBaseUrl, maxRetries: 3)))
                .Else(invalidBranch => invalidBranch
                    .Activity(new LogErrorActivity()))
            )
            
            .End()
            .Build();
    }

    /// <summary>
    /// Execute the workflow
    /// </summary>
    public async Task<WorkflowInstance> ExecuteAsync(string userId)
    {
        var workflow = BuildWorkflow();
        var engine = new WorkflowEngine();
        
        // Create initial data with user ID
        var initialData = new Dictionary<string, object>
        {
            ["userId"] = userId
        };
        
        // Create and execute workflow instance
        var instance = engine.CreateInstance(workflow, null, initialData);
        await engine.ExecuteToCompletion(instance);
        
        return instance;
        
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
