using Xunit;

namespace SeamTests;

public sealed class PatchCoordinatorTests
{
    private static readonly SeamPatchContext Install = new((nint)0x1000, 5, SeamPatchOperation.Install);

    [Fact]
    public void PatchWaitsForRegisteredCallAndPreventsNewCalls()
    {
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        using var writerStarted = new ManualResetEventSlim();
        using var writerEntered = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        using var readerStarted = new ManualResetEventSlim();
        using var readerEntered = new ManualResetEventSlim();
        Exception? writerError = null;
        Exception? readerError = null;
        IDisposable firstCall = coordinator.EnterExecution();
        var writer = new Thread(() =>
        {
            try
            {
                writerStarted.Set();
                using (coordinator.EnterPatch(Install))
                {
                    writerEntered.Set();
                    if (!releaseWriter.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("The test did not release its patch scope.");
                }
            }
            catch (Exception error) { writerError = error; }
        }) { IsBackground = true };
        var nextReader = new Thread(() =>
        {
            try
            {
                readerStarted.Set();
                using (coordinator.EnterExecution())
                    readerEntered.Set();
            }
            catch (Exception error) { readerError = error; }
        }) { IsBackground = true };
        writer.Start();
        try
        {
            Assert.True(writerStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(writerEntered.Wait(TimeSpan.FromMilliseconds(100)));
            firstCall.Dispose();
            Assert.True(writerEntered.Wait(TimeSpan.FromSeconds(5)));
            nextReader.Start();
            Assert.True(readerStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(readerEntered.Wait(TimeSpan.FromMilliseconds(100)));
        }
        finally
        {
            firstCall.Dispose();
            releaseWriter.Set();
            Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
            if ((nextReader.ThreadState & ThreadState.Unstarted) == 0)
                Assert.True(nextReader.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.Null(writerError);
        Assert.Null(readerError);
        Assert.True(readerEntered.IsSet);
    }

    [Fact]
    public void ExecutionScopesCanNestAndPatchUpgradeFailsImmediately()
    {
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.Zero);
        using (coordinator.EnterExecution())
        {
            using (coordinator.EnterExecution())
                Assert.Throws<InvalidOperationException>(() => coordinator.EnterPatch(Install));
            Assert.Throws<InvalidOperationException>(() => coordinator.EnterPatch(Install));
        }
        using (coordinator.EnterPatch(Install))
        {
            Assert.Throws<InvalidOperationException>(() => coordinator.EnterExecution());
            Assert.Throws<InvalidOperationException>(() => coordinator.EnterPatch(Install));
        }
        using (coordinator.EnterExecution()) { }
    }

    [Fact]
    public void PatchTimeoutDoesNotLeaveCoordinatorEntered()
    {
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromMilliseconds(50));
        Exception? error = null;
        using (coordinator.EnterExecution())
        {
            var writer = new Thread(() =>
            {
                try { using (coordinator.EnterPatch(Install)) { } }
                catch (Exception caught) { error = caught; }
            }) { IsBackground = true };
            writer.Start();
            Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
        }
        Assert.IsType<TimeoutException>(error);
        using (coordinator.EnterPatch(Install)) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossThreadDisposalIsRejectedAndOwnerCanStillRelease(bool write)
    {
        using var coordinator = new SeamCooperativeCoordinator();
        IDisposable scope = write ? coordinator.EnterPatch(Install) : coordinator.EnterExecution();
        Exception? error = null;
        var other = new Thread(() =>
        {
            try { scope.Dispose(); }
            catch (Exception caught) { error = caught; }
        }) { IsBackground = true };
        other.Start();
        try
        {
            Assert.True(other.Join(TimeSpan.FromSeconds(5)));
            Assert.IsType<InvalidOperationException>(error);
        }
        finally { scope.Dispose(); }
        scope.Dispose();
        using (coordinator.EnterPatch(Install)) { }
    }

    [Fact]
    public void DisposingActiveCoordinatorFailsWithoutBreakingItsScopes()
    {
        var coordinator = new SeamCooperativeCoordinator();
        using (coordinator.EnterExecution())
            Assert.Throws<InvalidOperationException>(() => coordinator.Dispose());
        coordinator.Dispose();
        coordinator.Dispose();
        Assert.Throws<ObjectDisposedException>(() => coordinator.EnterExecution());
        Assert.Throws<ObjectDisposedException>(() => coordinator.EnterPatch(Install));
    }

    [Fact]
    public void InvalidContextAndTimeoutAreRejectedBeforeEntry()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeamCooperativeCoordinator(TimeSpan.FromMilliseconds(-2)));
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.EnterPatch(new(0, 5, SeamPatchOperation.Install)));
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.EnterPatch(new(1, 0, SeamPatchOperation.Remove)));
        Assert.Throws<ArgumentOutOfRangeException>(() => coordinator.EnterPatch(new(1, 5, (SeamPatchOperation)100)));
        using (coordinator.EnterPatch(Install)) { }
    }
}
