using System.Text.Json.Nodes;
using FluNET.Classic.Core;
using FluNET.Classic.Hosting;
using FluNET.Classic.Runtime;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace FluNET.Classic.Tests;

public sealed class FileWriteConcurrencyTests
{
    private string _directory = string.Empty;

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "flunet-write-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void DeleteDirectory()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task Parallel_appends_to_one_file_deliver_every_line()
    {
        string file = Path.Combine(_directory, "race.txt");
        string[] items = Enumerable.Range(0, 400).Select(i => $"line-{i:D4}").ToArray();
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        var state = new RuntimeState();
        state.SetVariable("items", items);

        RuntimeResult result = await engine.RunAsync($$"""
            SAVE "" TO {{{file}}} USING OVERWRITE.
            FOR EACH [item] IN [items], PARALLEL 8, DO
                SAVE "[item]\n" TO {{{file}}} USING APPEND.
            END FOR.
            """, state);

        Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
        string[] written = await File.ReadAllLinesAsync(file);
        Assert.That(written, Is.EquivalentTo(items));
    }

    [Test]
    public async Task Parallel_overwrites_and_json_saves_to_one_file_do_not_fail()
    {
        string textFile = Path.Combine(_directory, "overwrite.txt");
        string jsonFile = Path.Combine(_directory, "doc.json");
        string[] items = Enumerable.Range(0, 200).Select(i => $"value-{i}").ToArray();
        using ServiceProvider host = FluNetHost.Create();
        ClassicEngine engine = host.GetRequiredService<ClassicEngine>();
        var state = new RuntimeState();
        state.SetVariable("items", items);
        state.SetVariable("doc", JsonNode.Parse("""{"name":"flunet"}""")!);

        RuntimeResult result = await engine.RunAsync($$"""
            FOR EACH [item] IN [items], PARALLEL 8, DO
                SAVE "[item]" TO {{{textFile}}}.
                SAVE "[item]" TO {{{textFile}}} USING ATOMIC.
                SAVE [doc] TO {{{jsonFile}}}.
            END FOR.
            """, state);

        Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
        Assert.That(items, Does.Contain(await File.ReadAllTextAsync(textFile)));
        Assert.That(JsonNode.Parse(await File.ReadAllTextAsync(jsonFile))!["name"]!.GetValue<string>(), Is.EqualTo("flunet"));
        Assert.That(Directory.GetFiles(_directory, "*.tmp"), Is.Empty, "ATOMIC writes must not leave temporary files behind.");
    }

    [Test]
    public async Task Write_lock_serializes_one_path_and_keeps_other_paths_concurrent()
    {
        string first = Path.Combine(_directory, "first.txt");
        string second = Path.Combine(_directory, "second.txt");
        string firstAlias = OperatingSystem.IsWindows() ? first.ToUpperInvariant() : Path.Combine(_directory, ".", "first.txt");

        using (IDisposable held = await FileWriteLock.AcquireAsync(first))
        {
            Task<IDisposable> other = FileWriteLock.AcquireAsync(second).AsTask();
            Assert.That(await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5))), Is.SameAs(other), "A different path must not wait.");
            (await other).Dispose();

            Task<IDisposable> same = FileWriteLock.AcquireAsync(firstAlias).AsTask();
            await Task.Delay(100);
            Assert.That(same.IsCompleted, Is.False, "The same normalized path must wait for the current writer.");

            held.Dispose();
            Assert.That(await Task.WhenAny(same, Task.Delay(TimeSpan.FromSeconds(5))), Is.SameAs(same), "Releasing the writer must admit the next one.");
            (await same).Dispose();
        }
    }

    [Test]
    public void Cancelled_wait_does_not_leak_the_lock()
    {
        string file = Path.Combine(_directory, "cancel.txt");
        IDisposable held = FileWriteLock.AcquireAsync(file).AsTask().GetAwaiter().GetResult();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        Assert.That(async () => await FileWriteLock.AcquireAsync(file, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());

        held.Dispose();
        Task<IDisposable> next = FileWriteLock.AcquireAsync(file).AsTask();
        Assert.That(next.Wait(TimeSpan.FromSeconds(5)), Is.True);
        next.Result.Dispose();
    }
}
