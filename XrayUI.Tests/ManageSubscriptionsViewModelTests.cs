using XrayUI.Models;
using XrayUI.ViewModels;

namespace XrayUI.Tests
{
    public class ManageSubscriptionsViewModelTests
    {
        [Fact]
        public async Task RefreshAll_UsesSnapshotAndClearsBusyStateAfterFailure()
        {
            var first = new SubscriptionEntry();
            var second = new SubscriptionEntry();
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IReadOnlyList<SubscriptionEntry>? batch = null;
            var vm = new ManageSubscriptionsViewModel([first, second], (entries, report) =>
            {
                batch = entries;
                report?.Invoke(1, entries.Count);
                return pending.Task;
            }, _ => throw new NotSupportedException(), _ => throw new NotSupportedException());

            var refresh = vm.RefreshAllCommand.ExecuteAsync(null);
            vm.Subscriptions.Remove(second);
            Assert.True(vm.IsRefreshingAll);
            Assert.Equal(1, vm.RefreshAllDone);
            Assert.Equal([first, second], batch);

            pending.SetException(new IOException());
            await Assert.ThrowsAsync<IOException>(() => refresh);
            Assert.False(vm.IsRefreshingAll);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CommitEdit_OnlyRollsBackBeforeSaveSucceeds(bool saveSucceeds)
        {
            var usage = new SubscriptionUserInfo(10, 20, 100, DateTimeOffset.UnixEpoch);
            var subscription = new SubscriptionEntry
            {
                Name = "Old",
                Url = "https://old.example/",
                Usage = usage,
                AutoRefreshIntervalMinutes = 60,
                LastRefreshAttempt = DateTimeOffset.UnixEpoch
            };
            IReadOnlyList<SubscriptionEntry>? refreshed = null;
            var vm = new ManageSubscriptionsViewModel([subscription], (entries, _) =>
            {
                refreshed = entries;
                return Task.FromException(new IOException("refresh failed"));
            }, _ => throw new NotSupportedException(), _ =>
                saveSucceeds ? Task.CompletedTask : Task.FromException(new IOException("save failed")));

            await vm.CommitEditAsync(subscription, "https://new.example/", " ", 0);

            Assert.Equal(saveSucceeds ? "https://new.example/" : "https://old.example/", subscription.Url);
            Assert.Equal(saveSucceeds ? "new.example" : "Old", subscription.Name);
            Assert.Equal(saveSucceeds ? default : usage, subscription.Usage);
            Assert.Equal(saveSucceeds ? 0 : 60, subscription.AutoRefreshIntervalMinutes);
            Assert.Equal(saveSucceeds ? null : DateTimeOffset.UnixEpoch, subscription.LastRefreshAttempt);
            Assert.Contains(saveSucceeds ? "refresh failed" : "save failed", subscription.LastError);
            if (saveSucceeds)
                Assert.Same(subscription, Assert.Single(refreshed!));
            else
                Assert.Null(refreshed);
        }
    }
}
