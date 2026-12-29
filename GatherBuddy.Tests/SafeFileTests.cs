using GatherBuddy.ForkLogic;
using Xunit;

public sealed class SafeFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gbr-safefile-").FullName;

    public void Dispose()
        => Directory.Delete(_dir, true);

    private string PathOf(string name)
        => Path.Combine(_dir, name);

    [Fact]
    public void A_write_replaces_the_file_and_leaves_nothing_beside_it()
    {
        var path = PathOf("gather-state-first.json");
        SafeFile.Write(path, "{ \"first\": true }");
        SafeFile.Write(path, "{ \"second\": true }");

        Assert.Equal("{ \"second\": true }", SafeFile.Read(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_file_that_is_being_swapped_in_is_waited_for()
    {
        var (path, backup) = (PathOf("settings.json"), PathOf("settings.bak"));
        var started = DateTime.UtcNow;
        Assert.False(SafeFile.AwaitSwap(path, backup, attempts: 5, waitMs: 2000));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
        File.WriteAllText(path, "{}");
        File.WriteAllText(backup, "{}");
        started = DateTime.UtcNow;
        Assert.True(SafeFile.AwaitSwap(path, backup, attempts: 5, waitMs: 2000));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
        // gone while its backup stands, as in the middle of the other window's write
        File.Delete(path);
        var writer = Task.Run(async () =>
        {
            await Task.Delay(150);
            File.WriteAllText(path, "{}");
        });
        Assert.True(SafeFile.AwaitSwap(path, backup, attempts: 40, waitMs: 50));
        writer.Wait();
        File.Delete(path);
        started = DateTime.UtcNow;
        Assert.False(SafeFile.AwaitSwap(path, backup, attempts: 3, waitMs: 100));
        Assert.InRange((DateTime.UtcNow - started).TotalMilliseconds, 150, 2000);
    }

    [Fact]
    public void A_read_waits_for_a_file_that_is_gone_while_its_backup_stands()
    {
        var (path, backup) = (PathOf("lists.json"), PathOf("lists.bak"));
        var started = DateTime.UtcNow;
        Assert.Throws<FileNotFoundException>(() => SafeFile.ReadSwapped(path, backup, attempts: 5, waitMs: 2000));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
        // gone between the two renames of the other window's write
        File.WriteAllText(backup, "old");
        var writer = Task.Run(async () =>
        {
            await Task.Delay(150);
            File.WriteAllText(path, "new");
        });
        Assert.Equal("new", SafeFile.ReadSwapped(path, backup, attempts: 40, waitMs: 50));
        writer.Wait();
        File.Delete(path);
        started = DateTime.UtcNow;
        Assert.Throws<FileNotFoundException>(() => SafeFile.ReadSwapped(path, backup, attempts: 3, waitMs: 100));
        Assert.InRange((DateTime.UtcNow - started).TotalMilliseconds, 150, 2000);
    }

    [Fact]
    public void What_could_not_be_read_is_kept_once_under_a_name_of_its_own()
    {
        var at = new DateTime(2026, 12, 29, 21, 5, 7);
        var first = SafeFile.KeepCopy(_dir, "crafting-lists.unreadable", "[ broken", at);
        Assert.Equal(PathOf("crafting-lists.unreadable-20261229-210507.json"), first);
        Assert.Equal("[ broken", File.ReadAllText(first));
        // the same text is kept once, whenever it comes
        File.WriteAllText(PathOf("auto_gather_lists.json"), "[ broken otherwise");
        Assert.Equal(first, SafeFile.KeepCopy(_dir, "crafting-lists.unreadable", "[ broken", at.AddDays(1)));
        var second = SafeFile.KeepCopy(_dir, "crafting-lists.unreadable", "[ broken otherwise", at.AddDays(1));
        Assert.Equal(PathOf("crafting-lists.unreadable-20261230-210507.json"), second);
        Assert.Equal(3, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void A_missing_file_fails_at_once_instead_of_waiting()
    {
        var started = DateTime.UtcNow;
        Assert.Throws<FileNotFoundException>(() => SafeFile.Read(PathOf("absent.json"), attempts: 5, waitMs: 2000));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_failed_write_keeps_the_old_file_and_cleans_up()
    {
        var path = PathOf("auto_gather_lists.json");
        SafeFile.Write(path, "old");
        Assert.ThrowsAny<IOException>(() => SafeFile.Write(Path.Combine(_dir, "no-such-folder", "x.json"), "new"));

        Assert.Equal("old", SafeFile.Read(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_reader_never_sees_half_a_file_while_another_window_writes()
    {
        var path  = PathOf("auto_gather_lists.json");
        var texts = new[] { new string('a', 400_000), new string('b', 400_000) };
        SafeFile.Write(path, texts[0]);

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
                SafeFile.Write(path, texts[i % 2]);
        });

        try
        {
            for (var i = 0; i < 300; i++)
                Assert.Contains(SafeFile.Read(path), texts);
        }
        finally
        {
            stop.Cancel();
            await writer;
        }
    }
}
