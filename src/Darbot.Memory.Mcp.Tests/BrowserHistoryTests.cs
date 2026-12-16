using Darbot.Memory.Mcp.Core.BrowserHistory;
using Darbot.Memory.Mcp.Core.Configuration;
using Darbot.Memory.Mcp.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Darbot.Memory.Mcp.Tests;

public class BrowserHistoryTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly Mock<ILogger<BrowserHistoryFileStorage>> _mockStorageLogger;
    private readonly IOptions<DarbotConfiguration> _options;

    public BrowserHistoryTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDirectory);

        _mockStorageLogger = new Mock<ILogger<BrowserHistoryFileStorage>>();

        var config = new DarbotConfiguration
        {
            Storage = new StorageConfiguration
            {
                BasePath = _tempDirectory
            },
            BrowserHistory = new BrowserHistoryConfiguration
            {
                Enabled = true,
                SupportedBrowsers = "Edge",
                MaxEntriesPerSync = 1000
            }
        };
        _options = Options.Create(config);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    [Fact]
    public async Task BrowserHistoryFileStorage_StoreBrowserHistoryAsync_CreatesFilesSuccessfully()
    {
        // Arrange
        var storage = new BrowserHistoryFileStorage(_options, _mockStorageLogger.Object);
        var testEntries = new[]
        {
            new BrowserHistoryEntry
            {
                Id = "1",
                Url = "https://example.com",
                Title = "Example Website",
                VisitTime = DateTime.UtcNow,
                VisitCount = 1,
                ProfileName = "Default",
                ProfilePath = "/path/to/profile",
                Hash = "test-hash-1"
            },
            new BrowserHistoryEntry
            {
                Id = "2",
                Url = "https://google.com",
                Title = "Google",
                VisitTime = DateTime.UtcNow.AddMinutes(-10),
                VisitCount = 5,
                ProfileName = "Default",
                ProfilePath = "/path/to/profile",
                Hash = "test-hash-2"
            }
        };

        // Act
        var result = await storage.StoreBrowserHistoryAsync(testEntries);

        // Assert
        Assert.True(result);

        // Check that files were created
        var profileDir = Path.Combine(_tempDirectory, "browser-history", "Default");
        Assert.True(Directory.Exists(profileDir));

        var currentMonth = DateTime.UtcNow.ToString("yyyy-MM");
        var monthlyFile = Path.Combine(profileDir, $"{currentMonth}.json");
        Assert.True(File.Exists(monthlyFile));
    }

    [Fact]
    public async Task BrowserHistoryFileStorage_SearchBrowserHistoryAsync_ReturnsCorrectResults()
    {
        // Arrange
        var storage = new BrowserHistoryFileStorage(_options, _mockStorageLogger.Object);
        var testEntries = new[]
        {
            new BrowserHistoryEntry
            {
                Id = "1",
                Url = "https://example.com/page1",
                Title = "Example Page 1",
                VisitTime = DateTime.UtcNow,
                VisitCount = 1,
                ProfileName = "Default",
                ProfilePath = "/path/to/profile",
                Hash = "test-hash-1"
            },
            new BrowserHistoryEntry
            {
                Id = "2",
                Url = "https://google.com",
                Title = "Google Search",
                VisitTime = DateTime.UtcNow.AddMinutes(-10),
                VisitCount = 5,
                ProfileName = "Default",
                ProfilePath = "/path/to/profile",
                Hash = "test-hash-2"
            }
        };

        await storage.StoreBrowserHistoryAsync(testEntries);

        var searchRequest = new BrowserHistorySearchRequest
        {
            Url = "example.com",
            Take = 10
        };

        // Act
        var result = await storage.SearchBrowserHistoryAsync(searchRequest);

        // Assert
        Assert.Single(result.Results);
        Assert.Equal("https://example.com/page1", result.Results[0].Url);
        Assert.Equal("Example Page 1", result.Results[0].Title);
    }
}