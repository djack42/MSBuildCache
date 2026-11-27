// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Cache.ContentStore.Hashing;
using DotNet.Globbing;
using Microsoft.Build.Construction;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.FileAccess;
using Microsoft.Build.Experimental.ProjectCache;
using Microsoft.MSBuildCache.Caching;
using Microsoft.MSBuildCache.FileAccess;
using Microsoft.MSBuildCache.Fingerprinting;
using Microsoft.MSBuildCache.Tests.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.MSBuildCache.Tests;

[TestClass]
public sealed class MSBuildCachePluginBaseTests
{
    private const string RepoRoot = @"X:\Repo";
    private const string UniqueOutputPath = "a.unique";
    private const string DuplicateOutputPath = "z.duplicate";
    private const string TrailingUniqueOutputPath = "zz.unique";

    [TestMethod]
    public void CheckForDuplicateOutputsDetectsConflictingDuplicateAfterUniqueOutput()
    {
        ContentHash previousHash = ContentHash.Random();
        ContentHash newHash = ContentHash.Random();
        while (newHash == previousHash)
        {
            newHash = ContentHash.Random();
        }

        NodeContext previousNode = CreateNode("previous.proj");
        previousNode.SetBuildResult(CreateBuildResult(previousHash));
        NodeContext currentNode = CreateNode("current.proj", [previousNode]);
        ConcurrentDictionary<string, NodeContext> outputProducer = CreateOutputProducer(previousNode);
        MockPluginLogger logger = new();

        CheckForDuplicateOutputs(
            logger,
            outputProducer,
            currentNode,
            newHash,
            [Glob.Parse(Path.Combine(RepoRoot, DuplicateOutputPath))]);

        Assert.AreSame(currentNode, outputProducer[UniqueOutputPath]);
        Assert.AreSame(previousNode, outputProducer[DuplicateOutputPath]);
        Assert.AreSame(currentNode, outputProducer[TrailingUniqueOutputPath]);
        Assert.HasCount(2, logger.LogEntries);
        Assert.AreEqual(PluginLogLevel.Error, logger.LogEntries[1].LogLevel);
        Assert.Contains("with a different hash", logger.LogEntries[1].Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CheckForDuplicateOutputsAllowsOrderedIdenticalDuplicateAfterUniqueOutput()
    {
        ContentHash hash = ContentHash.Random();
        NodeContext previousNode = CreateNode("previous.proj");
        previousNode.SetBuildResult(CreateBuildResult(hash));
        NodeContext currentNode = CreateNode("current.proj", [previousNode]);
        ConcurrentDictionary<string, NodeContext> outputProducer = CreateOutputProducer(previousNode);
        MockPluginLogger logger = new();

        CheckForDuplicateOutputs(
            logger,
            outputProducer,
            currentNode,
            hash,
            [Glob.Parse(Path.Combine(RepoRoot, DuplicateOutputPath))]);

        Assert.AreSame(currentNode, outputProducer[UniqueOutputPath]);
        Assert.AreSame(previousNode, outputProducer[DuplicateOutputPath]);
        Assert.AreSame(currentNode, outputProducer[TrailingUniqueOutputPath]);
        Assert.HasCount(2, logger.LogEntries);
        Assert.AreEqual(PluginLogLevel.Message, logger.LogEntries[1].LogLevel);
        Assert.Contains("Allowing as content is the same", logger.LogEntries[1].Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void CheckForDuplicateOutputsWarnsForUnorderedIdenticalDuplicateAfterUniqueOutput()
    {
        ContentHash hash = ContentHash.Random();
        NodeContext previousNode = CreateNode("previous.proj");
        previousNode.SetBuildResult(CreateBuildResult(hash));
        NodeContext currentNode = CreateNode("current.proj");
        ConcurrentDictionary<string, NodeContext> outputProducer = CreateOutputProducer(previousNode);
        MockPluginLogger logger = new();

        CheckForDuplicateOutputs(
            logger,
            outputProducer,
            currentNode,
            hash,
            [Glob.Parse(Path.Combine(RepoRoot, DuplicateOutputPath))]);

        Assert.AreSame(currentNode, outputProducer[UniqueOutputPath]);
        Assert.AreSame(previousNode, outputProducer[DuplicateOutputPath]);
        Assert.AreSame(currentNode, outputProducer[TrailingUniqueOutputPath]);
        Assert.HasCount(2, logger.LogEntries);
        Assert.AreEqual(PluginLogLevel.Warning, logger.LogEntries[1].LogLevel);
        Assert.Contains("there is no ordering between the two nodes", logger.LogEntries[1].Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void RepoRootOfProjectsInASubmoduleIsTheSuperproject()
    {
        string[] repoRoots = [@"X:\Super\Sub", @"X:\Super"];

        string? superproject = MSBuildCachePluginBase<PluginSettings>.GetOutermostRepoRoot(repoRoots);

        Assert.AreEqual(@"X:\Super", superproject);
        Assert.IsTrue(MSBuildCachePluginBase<PluginSettings>.AreInitializedSubmodules(superproject!, repoRoots, ["Sub"]));
    }

    [TestMethod]
    public void RepoRootOfProjectsInANestedSubmoduleIsTheSuperproject()
    {
        // "git submodule status --recursive" lists the nested submodules with paths relative to the superproject.
        string[] repoRoots = [@"X:\Super", @"X:\Super\Sub", @"X:\Super\Sub\Nested"];

        string? superproject = MSBuildCachePluginBase<PluginSettings>.GetOutermostRepoRoot(repoRoots);

        Assert.AreEqual(@"X:\Super", superproject);
        Assert.IsTrue(MSBuildCachePluginBase<PluginSettings>.AreInitializedSubmodules(superproject!, repoRoots, ["Sub", "Sub/Nested"]));
    }

    [TestMethod]
    public void NestedRepoWhichIsNotASubmoduleIsNotPartOfTheSuperproject()
    {
        // E.g. a clone inside the working tree, or an uninitialized submodule: the superproject's hashes do not cover its files.
        string[] repoRoots = [@"X:\Super", @"X:\Super\Clone"];

        Assert.IsFalse(MSBuildCachePluginBase<PluginSettings>.AreInitializedSubmodules(@"X:\Super", repoRoots, ["Sub"]));
    }

    [TestMethod]
    [DataRow(@"X:\Repo1", @"Y:\Repo2", DisplayName = "Unrelated repos")]
    [DataRow(@"X:\Repo", @"X:\Repo2", DisplayName = "Sibling repo whose path starts with the same characters")]
    public void UnrelatedReposHaveNoOutermostRepoRoot(string repoRoot1, string repoRoot2)
        => Assert.IsNull(MSBuildCachePluginBase<PluginSettings>.GetOutermostRepoRoot([repoRoot1, repoRoot2]));

    private static void CheckForDuplicateOutputs(
        MockPluginLogger logger,
        ConcurrentDictionary<string, NodeContext> outputProducer,
        NodeContext currentNode,
        ContentHash duplicateOutputHash,
        IReadOnlyCollection<Glob> identicalDuplicateOutputPatterns)
    {
        SortedDictionary<string, ContentHash> outputs = new(StringComparer.OrdinalIgnoreCase)
        {
            [UniqueOutputPath] = ContentHash.Random(),
            [DuplicateOutputPath] = duplicateOutputHash,
            [TrailingUniqueOutputPath] = ContentHash.Random(),
        };

        MSBuildCachePluginBase<PluginSettings>.CheckForDuplicateOutputs(
            logger,
            outputs,
            currentNode,
            outputProducer,
            RepoRoot,
            identicalDuplicateOutputPatterns);
    }

    private static ConcurrentDictionary<string, NodeContext> CreateOutputProducer(NodeContext previousNode)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            [DuplicateOutputPath] = previousNode,
        };

    private static NodeBuildResult CreateBuildResult(ContentHash duplicateOutputHash)
        => new(
            new SortedDictionary<string, ContentHash>(StringComparer.OrdinalIgnoreCase)
            {
                [DuplicateOutputPath] = duplicateOutputHash,
            },
            new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<NodeTargetResult>(),
            DateTime.UtcNow,
            DateTime.UtcNow,
            null);

    private static NodeContext CreateNode(string projectFileRelativePath, IReadOnlyList<NodeContext>? dependencies = null)
        => new(
            RepoRoot,
            new ProjectInstance(ProjectRootElement.Create()),
            dependencies ?? Array.Empty<NodeContext>(),
            projectFileRelativePath,
            new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    [TestMethod]
    [DoNotParallelize]
#pragma warning disable CA2000 // Ownership is transferred to the plugin; the finally block disposes only if EndBuildAsync did not.
    public async Task EndBuildAsyncDisposesCacheClientAndPreservesExceptionWhenAsynchronousPublishingFails()
    {
        FaultingCacheClient cacheClient = new("publishing");
        TestPlugin plugin = new();
        SetCacheClient(plugin, cacheClient);

        try
        {
            AggregateException exception = await Assert.ThrowsExactlyAsync<AggregateException>(
                () => plugin.EndBuildAsync(NullPluginLogger.Instance, CancellationToken.None));

            Assert.AreSame(cacheClient.ShutdownFailure, exception);
            Assert.IsTrue(cacheClient.DisposeCalled, "The cache client must be disposed after shutdown fails.");
        }
        finally
        {
            if (!cacheClient.DisposeCalled)
            {
                await plugin.DisposeAsync();
            }
        }
    }
#pragma warning restore CA2000

    [TestMethod]
    [DoNotParallelize]
#pragma warning disable CA2000 // Ownership is transferred to the plugins; the finally block avoids releasing a shared lock twice.
    public async Task EndBuildAsyncReleasesProcessAndDirectoryLocksWhenAsynchronousMaterializationFails()
    {
        string cacheRoot = Path.Combine(Path.GetTempPath(), "MSBuildCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheRoot);

        PluginSettings settings = new()
        {
            RepoRoot = cacheRoot,
            LocalCacheRootPath = cacheRoot,
        };

        FaultingCacheClient cacheClient = new("materialization");
        TestPlugin firstPlugin = new();
        TestPlugin secondPlugin = new();
        bool firstPluginAcquiredLocks = false;
        bool secondPluginAcquiredLocks = false;

        try
        {
            firstPluginAcquiredLocks = TryAcquireLock(firstPlugin, settings);
            Assert.IsTrue(firstPluginAcquiredLocks, "The first plugin must acquire both locks for the test to be valid.");
            SetCacheClient(firstPlugin, cacheClient);

            AggregateException exception = await Assert.ThrowsExactlyAsync<AggregateException>(
                () => firstPlugin.EndBuildAsync(NullPluginLogger.Instance, CancellationToken.None));
            Assert.AreSame(cacheClient.ShutdownFailure, exception);

            secondPluginAcquiredLocks = TryAcquireLock(secondPlugin, settings);
            Assert.IsTrue(
                secondPluginAcquiredLocks,
                "A subsequent plugin must be able to reacquire both the process-wide semaphore and cache directory lock.");
        }
#pragma warning restore CA2000
        finally
        {
            if (firstPluginAcquiredLocks && !cacheClient.DisposeCalled)
            {
                await firstPlugin.DisposeAsync();
            }

            if (secondPluginAcquiredLocks)
            {
                await secondPlugin.DisposeAsync();
            }

            Directory.Delete(cacheRoot, recursive: true);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task PluginNotRequiringExclusiveAccessIgnoresTheCacheDirectoryLock()
    {
        string cacheRoot = Path.Combine(Path.GetTempPath(), "MSBuildCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheRoot);

        PluginSettings settings = new()
        {
            RepoRoot = cacheRoot,
            LocalCacheRootPath = cacheRoot,
        };

#pragma warning disable CA2000 // Ownership is transferred to the plugin, disposed in the finally block.
        TestPlugin plugin = new(requiresExclusiveLocalCacheAccess: false);
#pragma warning restore CA2000
        bool pluginAcquiredLocks = false;

        // Another build holds the cache directory lock.
        using (DirectoryLock otherBuildLock = new(Path.Combine(cacheRoot, "MSBuildCache.lock"), NullPluginLogger.Instance))
        {
            try
            {
                Assert.IsTrue(otherBuildLock.Acquire(), "The other build must acquire the directory lock for the test to be valid.");

                pluginAcquiredLocks = TryAcquireLock(plugin, settings);
                Assert.IsTrue(pluginAcquiredLocks, "A plugin not requiring exclusive access must not wait for the directory lock.");
            }
            finally
            {
                if (pluginAcquiredLocks)
                {
                    await plugin.DisposeAsync();
                }
            }
        }

        Directory.Delete(cacheRoot, recursive: true);
    }

    [TestMethod]
    public async Task GetCacheResultSkipsCacheLookupWhenSkipCacheLookupIsSet()
    {
        await using TestPlugin plugin = new();
#pragma warning disable CA2000 // Ownership is transferred to the plugin, which disposes it.
        SetCacheClient(plugin, new FaultingCacheClient("lookup"));
#pragma warning restore CA2000
        SetProperty(plugin, "Settings", new PluginSettings { RepoRoot = RepoRoot, SkipCacheLookup = true });
        SetProperty(plugin, "Initialized", true);
        MethodInfo getCacheResultSingleMethod = typeof(MSBuildCachePluginBase<PluginSettings>).GetMethod(
            "GetCacheResultSingleAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        // The cache client throws when queried, so a cache miss shows the lookup was skipped.
        CacheResult result = await (Task<CacheResult>)getCacheResultSingleMethod.Invoke(
            plugin,
            [CreateNode("current.proj"), true, NullPluginLogger.Instance, CancellationToken.None])!;

        Assert.AreEqual(CacheResultType.CacheMiss, result.ResultType);
    }

    private static void SetProperty(TestPlugin plugin, string propertyName, object value)
        => typeof(MSBuildCachePluginBase<PluginSettings>)
            .GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(plugin, value);

    [TestMethod]
    [DoNotParallelize]
#pragma warning disable CA2000 // Ownership is transferred to the plugin, which EndBuildAsync disposes.
    public async Task EndBuildAsyncFailsTheBuildOnALateAccessReportedWhileItShutsDown()
    {
        string logRoot = Path.Combine(Path.GetTempPath(), "MSBuildCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logRoot);
        try
        {
            FileAccessRepository repository = new(NullPluginLogger.Instance, new PluginSettings { RepoRoot = logRoot });
            NodeContext nodeContext = new(
                logRoot,
                new ProjectInstance(ProjectRootElement.Create()),
                Array.Empty<NodeContext>(),
                "p.proj",
                new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                null,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            _ = repository.FinishProject(nodeContext);

            // MSBuild can still report a file access while the plugin ends: here, while the cache client shuts down.
            LateAccessCacheClient cacheClient = new(() => repository.AddFileAccess(nodeContext, CreateLateRead(Path.Combine(logRoot, "a.txt"))));
            TestPlugin plugin = new();
            SetCacheClient(plugin, cacheClient);
            SetFileAccessRepository(plugin, repository);

            MockPluginLogger logger = new();
            await plugin.EndBuildAsync(logger, CancellationToken.None);

            Assert.IsTrue(cacheClient.ShutdownCalled);
            Assert.Contains(
                entry => entry.LogLevel == PluginLogLevel.Error && entry.Message.StartsWith("The build may have cached incorrect results: 1 file access(es) reported after their project finished", StringComparison.Ordinal),
                logger.LogEntries);
        }
        finally
        {
            Directory.Delete(logRoot, recursive: true);
        }
    }
#pragma warning restore CA2000

    private static FileAccessData CreateLateRead(string path)
        => new(
            ReportedFileOperation.CreateFile,
            RequestedAccess.Read,
            processId: 123,
            id: 0,
            correlationId: 0,
            error: 0,
            DesiredAccess.GENERIC_READ,
            FlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
            path,
            processArgs: null,
            isAnAugmentedFileAccess: false);

    private static void SetFileAccessRepository(TestPlugin plugin, FileAccessRepository repository)
    {
        FieldInfo repositoryField = typeof(MSBuildCachePluginBase<PluginSettings>).GetField(
            "_fileAccessRepository",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        repositoryField.SetValue(plugin, repository);
    }

    private static void SetCacheClient(TestPlugin plugin, ICacheClient cacheClient)
    {
        FieldInfo cacheClientField = typeof(MSBuildCachePluginBase<PluginSettings>).GetField(
            "_cacheClient",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        cacheClientField.SetValue(plugin, cacheClient);
    }

    private static bool TryAcquireLock(TestPlugin plugin, PluginSettings settings)
    {
        MethodInfo tryAcquireLockMethod = typeof(MSBuildCachePluginBase<PluginSettings>).GetMethod(
            "TryAcquireLock",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (bool)tryAcquireLockMethod.Invoke(plugin, [settings, NullPluginLogger.Instance])!;
    }

    private sealed class TestPlugin : MSBuildCachePluginBase
    {
        public TestPlugin(bool requiresExclusiveLocalCacheAccess = true)
            => RequiresExclusiveLocalCacheAccess = requiresExclusiveLocalCacheAccess;

        protected override HashType HashType => HashType.Murmur;

        protected override bool RequiresExclusiveLocalCacheAccess { get; }

        protected override Task<ICacheClient> CreateCacheClientAsync(PluginLoggerBase logger, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class LateAccessCacheClient(Action onShutdown) : ICacheClient
    {
        public bool ShutdownCalled { get; private set; }

        public Task<NodeBuildResult> AddNodeAsync(
            NodeContext nodeContext,
            PathSet? pathSet,
            IReadOnlyCollection<string> outputPaths,
            Func<IReadOnlyDictionary<string, ContentHash>, NodeBuildResult> nodeBuildResultBuilder,
            bool publish,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<(PathSet?, NodeBuildResult?)> GetNodeAsync(
            NodeContext nodeContext,
            bool materializeOutputs,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            ShutdownCalled = true;
            onShutdown();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class FaultingCacheClient : ICacheClient
    {
        private readonly Task _backgroundOperation;

        public FaultingCacheClient(string operationName)
        {
            IOException backgroundFailure = new($"Asynchronous {operationName} failed.");
            _backgroundOperation = Task.FromException(backgroundFailure);
            ShutdownFailure = new AggregateException(backgroundFailure);
        }

        public bool DisposeCalled { get; private set; }

        public AggregateException ShutdownFailure { get; }

        public Task<NodeBuildResult> AddNodeAsync(
            NodeContext nodeContext,
            PathSet? pathSet,
            IReadOnlyCollection<string> outputPaths,
            Func<IReadOnlyDictionary<string, ContentHash>, NodeBuildResult> nodeBuildResultBuilder,
            bool publish,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<(PathSet?, NodeBuildResult?)> GetNodeAsync(
            NodeContext nodeContext,
            bool materializeOutputs,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _backgroundOperation;
            }
            catch (IOException)
            {
                throw ShutdownFailure;
            }
        }

        public ValueTask DisposeAsync()
        {
            DisposeCalled = true;
            return default;
        }
    }
}
