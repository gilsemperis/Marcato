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
/// 1. Two parallel API calls:
///    - GET user info (returns { firstName, lastName, zipCode })
///    - GET valid zip codes (returns string[])
/// 2. Join: Validate if user's zip is in valid list
/// 3. Decision:
///    - If valid: Submit user data to processing endpoint (with retry)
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

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userId = incomingToken.Data.TryGetValue("userId", out var id) ? id.ToString() : "unknown";
        Log(context, $"Fetching user info for userId: {userId}");

        var response = await _httpClient.GetStringAsync($"{_apiBaseUrl}/users/{userId}");
        var userInfo = JsonSerializer.Deserialize<Dictionary<string, object>>(response);

        var result = new TokenData();
        result.SetValue("userId", userId);
        result.SetValue("firstName", userInfo?["firstName"]?.ToString() ?? "");
        result.SetValue("lastName", userInfo?["lastName"]?.ToString() ?? "");
        result.SetValue("zipCode", userInfo?["zipCode"]?.ToString() ?? "");

        Log(context, $"User info fetched: {result.GetValue<string>("firstName")} {result.GetValue<string>("lastName")}");
        return result;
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

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Fetching valid zip codes");

        var response = await _httpClient.GetStringAsync($"{_apiBaseUrl}/valid-zipcodes");
        var zipCodes = JsonSerializer.Deserialize<string[]>(response) ?? Array.Empty<string>();

        var result = new TokenData();
        result.SetValue("validZipCodes", zipCodes);

        Log(context, $"Valid zip codes fetched: {zipCodes.Length} codes");
        return result;
    }
}

public class ValidateZipCodeActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var zipCode = incomingToken.Data.TryGetValue("zipCode", out var zip) ? zip?.ToString() : null;
        var validZipCodes = incomingToken.Data.TryGetValue("validZipCodes", out var codes)
            ? codes as string[] ?? Array.Empty<string>()
            : Array.Empty<string>();

        var isValid = !string.IsNullOrEmpty(zipCode) && validZipCodes.Contains(zipCode);
        Log(context, $"Validating zip code '{zipCode}': {(isValid ? "VALID" : "INVALID")}");

        var result = CopyData(incomingToken);
        result.SetValue("zipIsValid", isValid);
        return Task.FromResult(result);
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

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userData = new Dictionary<string, object>
        {
            ["userId"]    = incomingToken.Data.TryGetValue("userId",    out var id) ? id : "",
            ["firstName"] = incomingToken.Data.TryGetValue("firstName", out var fn) ? fn : "",
            ["lastName"]  = incomingToken.Data.TryGetValue("lastName",  out var ln) ? ln : "",
            ["zipCode"]   = incomingToken.Data.TryGetValue("zipCode",   out var zc) ? zc : ""
        };

        Log(context, $"Submitting user data for {userData["firstName"]} {userData["lastName"]}");

        Exception? lastException = null;
        for (int attempt = 1; attempt <= _maxRetries; attempt++)
        {
            try
            {
                var json = JsonSerializer.Serialize(userData);
                var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync($"{_apiBaseUrl}/submit", content);
                response.EnsureSuccessStatusCode();

                Log(context, $"User data submitted successfully on attempt {attempt}");

                var result = CopyData(incomingToken);
                result.SetValue("submitted", true);
                result.SetValue("attempts", attempt);
                return result;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Log(context, $"Attempt {attempt}/{_maxRetries} failed: {ex.Message}");
                if (attempt < _maxRetries)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
        }

        throw new InvalidOperationException(
            $"Failed to submit user data after {_maxRetries} attempts", lastException);
    }
}

public class LogErrorActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var zipCode = incomingToken.Data.TryGetValue("zipCode", out var zip) ? zip?.ToString() : "unknown";
        Log(context, $"User zip code '{zipCode}' is not in valid list - workflow terminated");

        var result = CopyData(incomingToken);
        result.SetValue("error", "Invalid zip code");
        return Task.FromResult(result);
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

    public WorkflowNet BuildWorkflow()
    {
        return new ActivityWorkflowBuilder("parallel-api-workflow")

            .Fork(fork => fork
                .Branch(b => b.Activity(new FetchUserInfoActivity(_httpClient, _apiBaseUrl)))
                .Branch(b => b.Activity(new FetchValidZipCodesActivity(_httpClient, _apiBaseUrl)))
            )

            .Activity(new ValidateZipCodeActivity())

            .Decision("check-zip-valid", decision => decision
                .Then(ctx => ctx.TryGetValue("zipIsValid", out object? valid) && valid is bool b && b,
                    validBranch => validBranch
                        .Activity(new SubmitUserDataActivity(_httpClient, _apiBaseUrl, maxRetries: 3)))
                .Else(invalidBranch => invalidBranch
                    .Activity(new LogErrorActivity()))
            )

            .Build();
    }

    public async Task<WorkflowInstance> ExecuteAsync(string userId)
    {
        var workflow = BuildWorkflow();
        var engine = new WorkflowEngine();
        var initialData = new Dictionary<string, object> { ["userId"] = userId };
        var instance = engine.CreateInstance(workflow, null, initialData);
        await engine.ExecuteToCompletion(instance);
        return instance;
    }
}
