using Xunit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Darbot.Memory.Mcp.Core.Configuration;
using Darbot.Memory.Mcp.Core.Interfaces;
using Darbot.Memory.Mcp.Core.Models;
using Darbot.Memory.Mcp.Core.Plugins;
using Darbot.Memory.Mcp.Storage.Providers;
using Moq;

namespace Darbot.Memory.Mcp.Tests;

public class WorkspaceTests : IDisposable
{
    private readonly Mock<ILogger<WorkspaceFileSystemStorageProvider>> _storageLoggerMock;
    private readonly Mock<ILogger<PluginRegistry>> _pluginLoggerMock;
    private readonly Mock<ILogger<OneNotePlugin>> _oneNoteLoggerMock;
    private readonly Mock<ILogger<GitHubPlugin>> _githubLoggerMock;
    private readonly Mock<IConversationFormatter> _formatterMock;
    private readonly IOptions<DarbotConfiguration> _configOptions;
    private readonly string _tempPath;

    public WorkspaceTests()
    {
        _storageLoggerMock = new Mock<ILogger<WorkspaceFileSystemStorageProvider>>();
        _pluginLoggerMock = new Mock<ILogger<PluginRegistry>>();
        _oneNoteLoggerMock = new Mock<ILogger<OneNotePlugin>>();
        _githubLoggerMock = new Mock<ILogger<GitHubPlugin>>();
        _formatterMock = new Mock<IConversationFormatter>();

        _tempPath = Path.Combine(Path.GetTempPath(), "darbot-workspace-tests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempPath);

        var config = new DarbotConfiguration
        {
            Storage = new StorageConfiguration
            {
                Provider = "FileSystem",
                FileSystem = new FileSystemConfiguration
                {
                    RootPath = _tempPath
                }
            }
        };

        _configOptions = Options.Create(config);
    }

    [Fact]
    public async Task WorkspaceFileSystemStorageProvider_CaptureCurrentWorkspace_CreatesValidWorkspace()
    {
        // Arrange
        var registry = new PluginRegistry(_pluginLoggerMock.Object);
        registry.RegisterPlugin(new OneNotePlugin(_oneNoteLoggerMock.Object));
        registry.RegisterPlugin(new GitHubPlugin(_githubLoggerMock.Object));

        var provider = new WorkspaceFileSystemStorageProvider(
            _configOptions, _formatterMock.Object, _storageLoggerMock.Object, registry);

        var options = new CaptureOptions
        {
            IncludeHistory = true,
            IncludeSensitive = false
        };

        // Act
        var workspace = await provider.CaptureCurrentWorkspaceAsync(options);

        // Assert
        Assert.NotNull(workspace);
        Assert.NotEmpty(workspace.WorkspaceId);
        Assert.NotEmpty(workspace.Name);
        Assert.NotNull(workspace.Device);
        Assert.NotNull(workspace.BrowserState);
        Assert.NotNull(workspace.ApplicationState);
        Assert.NotNull(workspace.Conversations);

        // Verify device info is captured
        Assert.Equal(Environment.MachineName, workspace.Device.DeviceName);
        Assert.Equal(Environment.UserName, workspace.Device.UserName);

        // Verify some data is captured from plugins
        Assert.True(workspace.ApplicationState.OneNoteNotebooks.Count > 0 ||
                   workspace.ApplicationState.GitHubRepos.Count > 0);
    }

    [Fact]
    public async Task WorkspaceFileSystemStorageProvider_StoreAndGetWorkspace_RoundTrip()
    {
        // Arrange
        var provider = new WorkspaceFileSystemStorageProvider(
            _configOptions, _formatterMock.Object, _storageLoggerMock.Object);

        var workspace = new WorkspaceContext
        {
            WorkspaceId = "test-workspace-123",
            Name = "Test Workspace",
            CreatedUtc = DateTime.UtcNow,
            LastAccessedUtc = DateTime.UtcNow,
            Device = new DeviceInfo
            {
                DeviceId = "test-device",
                DeviceName = "Test Device",
                OperatingSystem = "Test OS",
                Architecture = "x64",
                UserName = "TestUser",
                CaptureTime = DateTime.UtcNow
            },
            BrowserState = new BrowserState
            {
                Profiles = Array.Empty<BrowserProfile>().AsReadOnly(),
                OpenTabs = Array.Empty<BrowserTab>().AsReadOnly(),
                Bookmarks = Array.Empty<BrowserBookmark>().AsReadOnly(),
                RecentHistory = Array.Empty<BrowserHistoryEntry>().AsReadOnly(),
                Extensions = Array.Empty<BrowserExtension>().AsReadOnly(),
                Settings = new Dictionary<string, string>()
            },
            ApplicationState = new ApplicationState
            {
                OneNoteNotebooks = Array.Empty<OneNoteNotebook>().AsReadOnly(),
                StickyNotes = Array.Empty<StickyNote>().AsReadOnly(),
                GitHubRepos = Array.Empty<GitHubRepository>().AsReadOnly(),
                VSCodeWorkspaces = Array.Empty<VSCodeWorkspace>().AsReadOnly(),
                RunningApps = Array.Empty<OpenApplication>().AsReadOnly()
            },
            Conversations = Array.Empty<ConversationReference>().AsReadOnly()
        };

        // Act
        var storeResult = await provider.StoreWorkspaceAsync(workspace);
        var retrievedWorkspace = await provider.GetWorkspaceAsync(workspace.WorkspaceId);

        // Assert
        Assert.True(storeResult);
        Assert.NotNull(retrievedWorkspace);
        Assert.Equal(workspace.WorkspaceId, retrievedWorkspace.WorkspaceId);
        Assert.Equal(workspace.Name, retrievedWorkspace.Name);
        Assert.Equal(workspace.Device.DeviceName, retrievedWorkspace.Device.DeviceName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }
    }
}