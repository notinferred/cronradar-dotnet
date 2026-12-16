using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Moq.Protected;
using Xunit;
using CronRadarClient = CronRadar.CronRadar;

namespace CronRadar.Tests;

/// <summary>
/// Tests for HTTP communication in the CronRadar client.
/// Uses reflection to inject mock HttpClient for testing actual HTTP behavior.
/// </summary>
[Collection("CronRadar process configuration")]
public class CronRadarHttpTests : IDisposable
{
    private readonly string? _originalApiKey;
    private readonly bool _originalDebug;
    private Mock<HttpMessageHandler>? _mockHandler;
    private HttpClient? _mockClient;

    public CronRadarHttpTests()
    {
        _originalApiKey = Environment.GetEnvironmentVariable("CRONRADAR_API_KEY");
        _originalDebug = CronRadarClient.DebugLoggingEnabled;

        // Set up a test API key
        Environment.SetEnvironmentVariable("CRONRADAR_API_KEY", "test-api-key-123");
    }

    public void Dispose()
    {
        // Restore original environment
        Environment.SetEnvironmentVariable("CRONRADAR_API_KEY", _originalApiKey);
        CronRadarClient.DebugLoggingEnabled = _originalDebug;

        // Reset the static HttpClient to allow other tests to work
        ResetHttpClient();
    }

    private void ResetHttpClient()
    {
        var field = typeof(CronRadarClient).GetField("_httpClient", BindingFlags.Static | BindingFlags.NonPublic);
        field?.SetValue(null, null);
    }

    private void InjectMockHttpClient(Mock<HttpMessageHandler> mockHandler, string baseUrl = "https://cron.life")
    {
        _mockHandler = mockHandler;
        _mockClient = new HttpClient(mockHandler.Object)
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(5)
        };

        var field = typeof(CronRadarClient).GetField("_httpClient", BindingFlags.Static | BindingFlags.NonPublic);
        field?.SetValue(null, _mockClient);
    }

    #region Monitor Tests

    [Fact]
    public async Task MonitorAsync_KeyOverLimit_WarnsWithoutDebugAndSendsNothing()
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        var requests = 0;
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((_, _) => requests++)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);
        CronRadarClient.DebugLoggingEnabled = false;
        var originalError = Console.Error;
        var error = new System.IO.StringWriter();
        Console.SetError(error);
        try
        {
            await CronRadarClient.MonitorAsync(new string('k', 101), schedule: "0 2 * * *");
            await CronRadarClient.MonitorAsync(new string('k', 100), schedule: "0 2 * * *");
        }
        finally
        {
            Console.SetError(originalError);
        }

        Assert.Equal(1, requests);
        Assert.Contains("is 101 characters, over the maximum of 100", error.ToString());
    }

    [Fact]
    public void Monitor_SendsGetRequest_ToCorrectUrl()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                capturedMethod = req.Method;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.Monitor("test-job");

        // Assert
        Assert.Equal(HttpMethod.Get, capturedMethod);
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123", capturedUrl);
    }

    [Fact]
    public void Monitor_Handles200OkResponse_WithoutError()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act & Assert - should not throw
        var exception = Record.Exception(() => CronRadarClient.Monitor("test-job"));
        Assert.Null(exception);
    }

    [Fact]
    public void Monitor_HandlesNetworkTimeout_Gracefully()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Request timed out"));

        InjectMockHttpClient(mockHandler);

        // Act & Assert - should not throw (silent error handling)
        var exception = Record.Exception(() => CronRadarClient.Monitor("test-job"));
        Assert.Null(exception);
    }

    [Fact]
    public void Monitor_HandlesConnectionRefused_Gracefully()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        InjectMockHttpClient(mockHandler);

        // Act & Assert - should not throw (silent error handling)
        var exception = Record.Exception(() => CronRadarClient.Monitor("test-job"));
        Assert.Null(exception);
    }

    [Fact]
    public void Monitor_With404AndSchedule_TriggersSyncMonitor()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        var callCount = 0;
        var capturedUrls = new System.Collections.Generic.List<string>();

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrls.Add(req.RequestUri?.PathAndQuery ?? "");
                callCount++;
            })
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                // First call returns 404, subsequent calls return 200
                if (req.RequestUri?.PathAndQuery?.Contains("/api/v1/sync") == true)
                    return new HttpResponseMessage(HttpStatusCode.OK);
                if (callCount == 1)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.Monitor("test-job", "* * * * *");

        // Assert - should have called /api/v1/sync after 404
        Assert.Contains(capturedUrls, u => u.Contains("/api/v1/sync"));
    }

    [Fact]
    public void Monitor_With404WithoutSchedule_DoesNotTriggerSync()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        var capturedUrls = new System.Collections.Generic.List<string>();

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrls.Add(req.RequestUri?.PathAndQuery ?? "");
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.Monitor("test-job"); // No schedule provided

        // Assert - should NOT have called /api/v1/sync
        Assert.DoesNotContain(capturedUrls, u => u.Contains("/api/v1/sync"));
    }

    [Fact]
    public void Monitor_UrlEncodesSpecialCharacters_InMonitorKey()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.Monitor("test job/special&chars");

        // Assert - special characters should be URL encoded
        Assert.NotNull(capturedUrl);
        Assert.Contains("test%20job%2Fspecial%26chars", capturedUrl);
    }

    #endregion

    #region StartJob Tests

    [Fact]
    public void StartJob_SendsPostRequest_ToStartEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                capturedMethod = req.Method;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.StartJob("test-job");

        // Assert
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123/start", capturedUrl);
    }

    [Fact]
    public void StartJob_IncludesScheduleQueryParam_WhenProvided()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.StartJob("test-job", "*/5 * * * *");

        // Assert
        Assert.NotNull(capturedUrl);
        Assert.Contains("schedule=", capturedUrl);
        Assert.Contains("%2A%2F5", capturedUrl); // */5 URL encoded
    }

    [Fact]
    public void StartJob_With404AndSchedule_TriggersAutoRegistration()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        var callCount = 0;
        var capturedUrls = new System.Collections.Generic.List<string>();

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrls.Add(req.RequestUri?.PathAndQuery ?? "");
                callCount++;
            })
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                if (req.RequestUri?.PathAndQuery?.Contains("/api/v1/sync") == true)
                    return new HttpResponseMessage(HttpStatusCode.OK);
                if (callCount == 1)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.StartJob("test-job", "* * * * *");

        // Assert
        Assert.Contains(capturedUrls, u => u.Contains("/api/v1/sync"));
    }

    [Fact]
    public void StartJob_With404WithoutSchedule_DoesNotTriggerSync()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        var capturedUrls = new System.Collections.Generic.List<string>();

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrls.Add(req.RequestUri?.PathAndQuery ?? "");
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.StartJob("test-job"); // No schedule

        // Assert
        Assert.DoesNotContain(capturedUrls, u => u.Contains("/api/v1/sync"));
    }

    #endregion

    #region CompleteJob Tests

    [Fact]
    public void Lifecycle_IncludesExecutionCorrelationAndAttempt()
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => capturedUrl = request.RequestUri?.PathAndQuery)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);

        CronRadarClient.StartJob("test-job", apiKey: "test-api-key-123", executionId: "run 42", attempt: 2);

        Assert.NotNull(capturedUrl);
        Assert.Contains("run_id=run%2042", capturedUrl);
        Assert.Contains("attempt=2", capturedUrl);
    }

    [Fact]
    public void CompleteJob_SendsPostRequest_ToCompleteEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                capturedMethod = req.Method;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.CompleteJob("test-job");

        // Assert
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123/complete", capturedUrl);
    }

    [Fact]
    public async Task CompleteJobAsync_SendsOnlyBoundedOutcomeValuesAsJson()
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedBody = null;
        mockHandler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>(async (request, _) => capturedBody = request.Content == null ? null : await request.Content.ReadAsStringAsync())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);

        await CronRadarClient.CompleteJobAsync("test-job", outcomes: new System.Collections.Generic.Dictionary<string, object>
        {
            ["records_processed"] = 42,
            ["successful"] = true
        });

        var json = JsonSerializer.Deserialize<JsonElement>(capturedBody!);
        Assert.Equal(42, json.GetProperty("outcomes").GetProperty("records_processed").GetInt32());
        Assert.True(json.GetProperty("outcomes").GetProperty("successful").GetBoolean());
    }

    [Fact]
    public void CompleteJob_InvalidOutcomeNeverThrowsOrSends()
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("must not send"));
        InjectMockHttpClient(mockHandler);
        var error = Record.Exception(() => CronRadarClient.CompleteJob("test-job", outcomes: new System.Collections.Generic.Dictionary<string, object> { ["payload"] = "sensitive" }));
        Assert.Null(error);
    }

    #endregion

    #region FailJob Tests

    [Fact]
    public void FailJob_SendsPostRequest_ToFailEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                capturedMethod = req.Method;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.FailJob("test-job");

        // Assert
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123/fail", capturedUrl);
    }

    [Fact]
    public void FailJob_IncludesMessageQueryParam_WhenProvided()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.FailJob("test-job", "Job failed due to timeout");

        // Assert
        Assert.NotNull(capturedUrl);
        Assert.Contains("message=", capturedUrl);
        Assert.Contains("Job%20failed%20due%20to%20timeout", capturedUrl);
    }

    [Fact]
    public void FailJob_UrlEncodesSpecialCharacters_InMessage()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.FailJob("test-job", "Error: 404 & Not Found!");

        // Assert
        Assert.NotNull(capturedUrl);
        // Special characters should be URL encoded
        Assert.Contains("%26", capturedUrl); // &
        Assert.Contains("%21", capturedUrl); // !
    }

    #endregion

    #region SyncMonitor Tests

    [Fact]
    public void SyncMonitor_SendsPostRequest_ToApiSyncEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;
        HttpMethod? capturedMethod = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                capturedMethod = req.Method;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.SyncMonitor("test-job", "* * * * *");

        // Assert
        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("/api/v1/sync", capturedUrl);
    }

    [Fact]
    public void SyncMonitor_IncludesBasicAuthHeader()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedAuthHeader = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedAuthHeader = req.Headers.Authorization?.ToString();
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.SyncMonitor("test-job", "* * * * *");

        // Assert
        Assert.NotNull(capturedAuthHeader);
        Assert.StartsWith("Basic ", capturedAuthHeader);

        // Decode and verify it's the API key with empty password
        var base64 = capturedAuthHeader.Replace("Basic ", "");
        var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        Assert.Equal("test-api-key-123:", decoded);
    }

    [Fact]
    public async Task SyncMonitor_SendsCorrectJsonPayload()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedBody = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                if (req.Content != null)
                {
                    capturedBody = await req.Content.ReadAsStringAsync();
                }
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.SyncMonitor("test-job", "*/5 * * * *", "manual", "Test Job Name");

        // Assert
        Assert.NotNull(capturedBody);
        var payload = JsonSerializer.Deserialize<JsonElement>(capturedBody);

        Assert.Equal("manual", payload.GetProperty("source").GetString());
        var monitors = payload.GetProperty("monitors");
        Assert.Equal(1, monitors.GetArrayLength());

        var monitor = monitors[0];
        Assert.Equal("test-job", monitor.GetProperty("key").GetString());
        Assert.Equal("Test Job Name", monitor.GetProperty("name").GetString());
        Assert.Equal("*/5 * * * *", monitor.GetProperty("schedule").GetString());
        Assert.Equal(60, monitor.GetProperty("gracePeriod").GetInt32());
    }

    [Theory]
    [InlineData("@daily")]
    [InlineData("@HOURLY")]
    [InlineData("@annually")]
    [InlineData("@midnight")]
    [InlineData("@yearly")]
    [InlineData("@monthly")]
    [InlineData("@weekly")]
    public void SyncMonitor_SendsScheduleShortcutUnchanged(string schedule)
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedBody = null;
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedBody = req.Content?.ReadAsStringAsync().Result)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);

        CronRadarClient.SyncMonitor("test-job", schedule);

        Assert.NotNull(capturedBody);
        var monitor = JsonSerializer.Deserialize<JsonElement>(capturedBody!).GetProperty("monitors")[0];
        Assert.Equal(schedule, monitor.GetProperty("schedule").GetString());
    }

    [Fact]
    public void SyncMonitor_RebootShortcut_SendsNothing()
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        var requests = 0;
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((_, _) => requests++)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);

        CronRadarClient.SyncMonitor("test-job", "@reboot");

        Assert.Equal(0, requests);
    }

    [Fact]
    public void SyncMonitor_GeneratesReadableName_WhenNotProvided()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedBody = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                if (req.Content != null)
                {
                    capturedBody = await req.Content.ReadAsStringAsync();
                }
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        CronRadarClient.SyncMonitor("check-overdue-pings", "* * * * *"); // No name provided

        // Assert
        Assert.NotNull(capturedBody);
        var payload = JsonSerializer.Deserialize<JsonElement>(capturedBody);
        var monitor = payload.GetProperty("monitors")[0];

        // check-overdue-pings should become "Check Overdue Pings"
        Assert.Equal("Check Overdue Pings", monitor.GetProperty("name").GetString());
    }

    #endregion

    #region Async Method Tests

    [Fact]
    public async Task MonitorAsync_SendsGetRequest_ToCorrectUrl()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        await CronRadarClient.MonitorAsync("test-job");

        // Assert
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123", capturedUrl);
    }

    [Fact]
    public async Task StartJobAsync_SendsPostRequest_ToStartEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        await CronRadarClient.StartJobAsync("test-job");

        // Assert
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123/start", capturedUrl);
    }

    [Fact]
    public async Task CompleteJobAsync_SendsPostRequest_ToCompleteEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        await CronRadarClient.CompleteJobAsync("test-job");

        // Assert
        Assert.Equal("/api/v1/ping/test-job/test-api-key-123/complete", capturedUrl);
    }

    [Fact]
    public async Task FailJobAsync_SendsPostRequest_ToFailEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        await CronRadarClient.FailJobAsync("test-job", "Test error");

        // Assert
        Assert.NotNull(capturedUrl);
        Assert.StartsWith("/api/v1/ping/test-job/test-api-key-123/fail", capturedUrl);
        Assert.Contains("message=Test%20error", capturedUrl);
    }

    [Fact]
    public async Task SyncMonitorAsync_SendsPostRequest_ToApiSyncEndpoint()
    {
        // Arrange
        var mockHandler = new Mock<HttpMessageHandler>();
        string? capturedUrl = null;

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        InjectMockHttpClient(mockHandler);

        // Act
        await CronRadarClient.SyncMonitorAsync("test-job", "* * * * *");

        // Assert
        Assert.Equal("/api/v1/sync", capturedUrl);
    }

    #endregion

    #region SyncMonitors Tests

    private List<JsonElement> CaptureSyncBodies(HttpStatusCode status = HttpStatusCode.OK)
    {
        var bodies = new List<JsonElement>();
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                bodies.Add(JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync()));
                return new HttpResponseMessage(status) { Content = new StringContent("{}") };
            });
        InjectMockHttpClient(mockHandler);
        return bodies;
    }

    private static List<MonitorDefinition> Definitions(int count) =>
        Enumerable.Range(0, count).Select(i => new MonitorDefinition { Key = $"job-{i}", Schedule = "0 2 * * *" }).ToList();

    [Fact]
    public async Task SyncMonitorsAsync_SendsDayMatchingOnlyWhenSet()
    {
        var bodies = CaptureSyncBodies();
        var monitors = new List<MonitorDefinition>
        {
            new() { Key = "both-job", Schedule = "0 2 1 * 1", DayMatching = DayMatching.Both },
            new() { Key = "unset-job", Schedule = "0 2 1 * 1" },
            new() { Key = "invalid-job", Schedule = "0 2 1 * 1", DayMatching = "sometimes" }
        };

        await CronRadarClient.SyncMonitorsAsync(monitors, "hangfire");

        var sent = Assert.Single(bodies).GetProperty("monitors");
        Assert.Equal("both", sent[0].GetProperty("dayMatching").GetString());
        Assert.False(sent[1].TryGetProperty("dayMatching", out _));
        Assert.False(sent[2].TryGetProperty("dayMatching", out _));
    }

    [Fact]
    public void SyncMonitor_SendsDayMatchingOnlyWhenSet()
    {
        var bodies = CaptureSyncBodies();

        CronRadarClient.SyncMonitor("a-job", "0 2 1 * 1", "manual", apiKey: "k", dayMatching: "either");
        CronRadarClient.SyncMonitor("b-job", "0 2 1 * 1", "manual", apiKey: "k");

        Assert.Equal("either", bodies[0].GetProperty("monitors")[0].GetProperty("dayMatching").GetString());
        Assert.False(bodies[1].GetProperty("monitors")[0].TryGetProperty("dayMatching", out _));
    }

    private string? CaptureStartUrl(Action<string> start)
    {
        var mockHandler = new Mock<HttpMessageHandler>();
        string? url = null;
        mockHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => url = request.RequestUri?.PathAndQuery)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        InjectMockHttpClient(mockHandler);
        start("test-job");
        return url;
    }

    [Fact]
    public void StartJob_WithScheduleAndDayMatching_AddsDayMatchingQuery()
    {
        var url = CaptureStartUrl(key => CronRadarClient.StartJob(key, "0 2 1 * 1", "k", dayMatching: "both"));

        Assert.Contains("schedule=", url);
        Assert.Contains("dayMatching=both", url);
    }

    [Fact]
    public void StartJob_WithoutDayMatching_OmitsIt()
    {
        var url = CaptureStartUrl(key => CronRadarClient.StartJob(key, "0 2 1 * 1", "k"));

        Assert.DoesNotContain("dayMatching", url);
    }

    [Fact]
    public void StartJob_WithoutSchedule_OmitsDayMatching()
    {
        var url = CaptureStartUrl(key => CronRadarClient.StartJob(key, apiKey: "k", dayMatching: "both"));

        Assert.DoesNotContain("dayMatching", url);
    }

    [Fact]
    public void StartJob_WithUnknownDayMatching_OmitsIt()
    {
        var url = CaptureStartUrl(key => CronRadarClient.StartJob(key, "0 2 1 * 1", "k", dayMatching: "sometimes"));

        Assert.DoesNotContain("dayMatching", url);
    }

    [Fact]
    public async Task SyncMonitorsAsync_UpToTheRequestLimit_ReconcilesInOneRequest()
    {
        var bodies = CaptureSyncBodies();

        await CronRadarClient.SyncMonitorsAsync(Definitions(1000), "hangfire");

        var body = Assert.Single(bodies);
        Assert.Equal("reconcile", body.GetProperty("mode").GetString());
        Assert.Equal(1000, body.GetProperty("monitors").GetArrayLength());
    }

    [Fact]
    public async Task SyncMonitorsAsync_UpToTheRequestLimit_SendsNoPartFields()
    {
        var bodies = CaptureSyncBodies();

        await CronRadarClient.SyncMonitorsAsync(Definitions(1000), "hangfire");

        Assert.False(Assert.Single(bodies).TryGetProperty("syncId", out _));
    }

    [Fact]
    public async Task SyncMonitorsAsync_AboveTheRequestLimit_SendsOneReconcileInParts()
    {
        var bodies = CaptureSyncBodies();

        await CronRadarClient.SyncMonitorsAsync(Definitions(2500), "hangfire");

        Assert.Equal(new[] { 1000, 1000, 500 }, bodies.Select(b => b.GetProperty("monitors").GetArrayLength()));
        Assert.All(bodies, b => Assert.Equal("reconcile-part", b.GetProperty("mode").GetString()));
        Assert.All(bodies, b => Assert.Equal("hangfire", b.GetProperty("source").GetString()));
        Assert.Single(bodies.Select(b => b.GetProperty("syncId").GetString()).Distinct());
        Assert.Equal(new[] { 1, 2, 3 }, bodies.Select(b => b.GetProperty("part").GetInt32()));
        Assert.All(bodies, b => Assert.Equal(3, b.GetProperty("parts").GetInt32()));
        var keys = bodies.SelectMany(b => b.GetProperty("monitors").EnumerateArray()).Select(m => m.GetProperty("key").GetString()).ToList();
        Assert.Equal(Definitions(2500).Select(d => d.Key), keys);
    }

    [Fact]
    public async Task SyncMonitorsAsync_EachSyncUsesANewSyncId()
    {
        var bodies = CaptureSyncBodies();

        await CronRadarClient.SyncMonitorsAsync(Definitions(1500), "hangfire");
        await CronRadarClient.SyncMonitorsAsync(Definitions(1500), "hangfire");

        Assert.Equal(2, bodies.Select(b => b.GetProperty("syncId").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task SyncMonitorsAsync_RejectedPart_StopsWithoutThrowing()
    {
        var bodies = CaptureSyncBodies(HttpStatusCode.TooManyRequests);

        await CronRadarClient.SyncMonitorsAsync(Definitions(2500), "hangfire");

        Assert.Single(bodies);
    }

    private List<JsonElement> CaptureSyncBodies(Queue<(HttpStatusCode Status, int? RetryAfterSeconds)> responses)
    {
        var bodies = new List<JsonElement>();
        var mockHandler = new Mock<HttpMessageHandler>();
        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                bodies.Add(JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync()));
                var (status, retryAfter) = responses.Count > 0 ? responses.Dequeue() : (HttpStatusCode.OK, null);
                var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
                if (retryAfter is { } seconds)
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return response;
            });
        InjectMockHttpClient(mockHandler);
        return bodies;
    }

    private static async Task<List<TimeSpan>> RecordingDelays(Func<Task> act)
    {
        var field = typeof(CronRadarClient).GetField("_delay", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = field.GetValue(null);
        var delays = new List<TimeSpan>();
        field.SetValue(null, new Func<TimeSpan, Task>(delay => { delays.Add(delay); return Task.CompletedTask; }));
        try { await act(); }
        finally { field.SetValue(null, original); }
        return delays;
    }

    [Fact]
    public async Task SyncMonitorsAsync_RateLimitedPart_WaitsForRetryAfterAndResendsIt()
    {
        var bodies = CaptureSyncBodies(new Queue<(HttpStatusCode, int?)>(new (HttpStatusCode, int?)[]
        {
            (HttpStatusCode.OK, null), ((HttpStatusCode)429, 20)
        }));

        var delays = await RecordingDelays(() => CronRadarClient.SyncMonitorsAsync(Definitions(2500), "hangfire"));

        Assert.Equal(new[] { TimeSpan.FromSeconds(20) }, delays);
        Assert.Equal(new[] { 1, 2, 2, 3 }, bodies.Select(b => b.GetProperty("part").GetInt32()));
    }

    [Fact]
    public async Task SyncMonitorsAsync_RateLimitWaitsBeyondTheBudget_StopTheSync()
    {
        var bodies = CaptureSyncBodies(new Queue<(HttpStatusCode, int?)>(new (HttpStatusCode, int?)[]
        {
            ((HttpStatusCode)429, 60), ((HttpStatusCode)429, 50), ((HttpStatusCode)429, 30)
        }));

        var delays = await RecordingDelays(() => CronRadarClient.SyncMonitorsAsync(Definitions(2500), "hangfire"));

        Assert.Equal(new[] { TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50) }, delays);
        Assert.Equal(3, bodies.Count);
    }

    [Fact]
    public async Task SyncMonitorsAsync_RateLimitedSingleRequest_IsNotRetried()
    {
        var bodies = CaptureSyncBodies(new Queue<(HttpStatusCode, int?)>(new (HttpStatusCode, int?)[]
        {
            ((HttpStatusCode)429, 20)
        }));

        var delays = await RecordingDelays(() => CronRadarClient.SyncMonitorsAsync(Definitions(10), "hangfire"));

        Assert.Empty(delays);
        Assert.Single(bodies);
    }

    [Fact]
    public async Task SyncMonitorsAsync_AboveWhatOneReconcileCanCarry_SendsNothing()
    {
        var bodies = CaptureSyncBodies();

        await CronRadarClient.SyncMonitorsAsync(Definitions(100_001), "hangfire");

        Assert.Empty(bodies);
    }

    [Fact]
    public async Task SyncMonitorsAsync_InvalidEntry_SendsNothing()
    {
        var bodies = CaptureSyncBodies();
        var definitions = Definitions(1500);
        definitions[1200].Schedule = "not a schedule";

        await CronRadarClient.SyncMonitorsAsync(definitions, "hangfire");

        Assert.Empty(bodies);
    }

    #endregion
}
