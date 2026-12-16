using System.Text.Json;
using Darbot.Memory.Mcp.Core.Configuration;
using Darbot.Memory.Mcp.Core.Interfaces;
using Darbot.Memory.Mcp.Core.Models;
using Darbot.Memory.Mcp.Core.Services;
using Darbot.Memory.Mcp.Storage.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Darbot.Memory.Mcp.Tests;

public class SearchFunctionalityTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly FileSystemStorageProvider _storageProvider;
    private readonly IConversationFormatter _formatter;
    private readonly IHashCalculator _hashCalculator;

    public SearchFunctionalityTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDirectory);

        var config = new DarbotConfiguration
        {
            Storage = new StorageConfiguration
            {
                BasePath = _tempDirectory,
                FileSystem = new FileSystemConfiguration
                {
                    RootPath = _tempDirectory
                }
            }
        };

        var options = Options.Create(config);
        var logger = Mock.Of<ILogger<FileSystemStorageProvider>>();

        _formatter = new ConversationFormatter();
        _hashCalculator = new HashCalculator();
        _storageProvider = new FileSystemStorageProvider(options, _formatter, logger);

        // Setup some test data
        SetupTestData().Wait();
    }

    private async Task SetupTestData()
    {
        var testTurns = new[]
        {
            new ConversationTurn
            {
                ConversationId = "test-conv-1",
                TurnNumber = 1,
                UtcTimestamp = DateTime.UtcNow.AddDays(-2),
                Prompt = "Hello, can you help me with Python programming?",
                Model = "gpt-4o",
                Response = "Sure! I'd be happy to help you with Python programming. What specific topic would you like to learn about?",
                ToolsUsed = new[] { "python_executor" }
            },
            new ConversationTurn
            {
                ConversationId = "test-conv-1",
                TurnNumber = 2,
                UtcTimestamp = DateTime.UtcNow.AddDays(-2).AddMinutes(5),
                Prompt = "Show me how to create a list in Python",
                Model = "gpt-4o",
                Response = "Here's how to create a list in Python:\n\n```python\nmy_list = [1, 2, 3, 4, 5]\n```",
                ToolsUsed = new[] { "python_executor", "code_formatter" }
            },
            new ConversationTurn
            {
                ConversationId = "test-conv-2",
                TurnNumber = 1,
                UtcTimestamp = DateTime.UtcNow.AddDays(-1),
                Prompt = "What's the weather like today?",
                Model = "gpt-3.5-turbo",
                Response = "I don't have access to real-time weather data. Please check a weather service.",
                ToolsUsed = Array.Empty<string>()
            },
            new ConversationTurn
            {
                ConversationId = "test-conv-3",
                TurnNumber = 1,
                UtcTimestamp = DateTime.UtcNow,
                Prompt = "Explain machine learning concepts",
                Model = "claude-3",
                Response = "Machine learning is a subset of artificial intelligence that focuses on algorithms that can learn from and make predictions on data.",
                ToolsUsed = new[] { "search_knowledge" }
            }
        };

        foreach (var turn in testTurns)
        {
            var turnWithHash = turn with { Hash = _hashCalculator.CalculateHash(turn) };
            await _storageProvider.WriteConversationTurnAsync(turnWithHash);
        }
    }

    [Fact]
    public async Task SearchConversations_WithTextSearch_ReturnsMatchingResults()
    {
        // Arrange
        var request = new ConversationSearchRequest
        {
            SearchText = "Python",
            Take = 10
        };

        // Act
        var result = await _storageProvider.SearchConversationsAsync(request);

        // Assert
        Assert.True(result.Results.Count >= 2);
        Assert.All(result.Results, r =>
            Assert.True(r.Prompt.Contains("Python", StringComparison.OrdinalIgnoreCase) ||
                       r.Response.Contains("Python", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task SearchConversations_WithPagination_RespectsLimits()
    {
        // Arrange
        var request = new ConversationSearchRequest
        {
            Skip = 1,
            Take = 2
        };

        // Act
        var result = await _storageProvider.SearchConversationsAsync(request);

        // Assert
        Assert.True(result.Results.Count <= 2);
        Assert.Equal(1, result.Skip);
        Assert.Equal(2, result.Take);
        Assert.Equal(4, result.TotalCount); // Total number of test turns
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }
}