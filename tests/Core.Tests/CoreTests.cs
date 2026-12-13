using System.Drawing;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HarkDesktop;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace HarkDesktop.Tests;

public class TransportTests
{
    static byte[] Pull(JsonObject env, Func<JsonObject, JsonObject> piece)
    {
        var chunks = env["chunks"]!.GetValue<int>();
        var buf = new List<byte>();
        for (var i = 0; i < chunks; i++)
        {
            var p = piece(new JsonObject { ["id"] = env["_big"]!.GetValue<string>(), ["seq"] = i });
            var part = Convert.FromBase64String(p["b64"]!.GetValue<string>());
            Assert.Equal(p["sha256"]!.GetValue<string>(), BigStore.Hex(SHA256.HashData(part)));
            Assert.Equal(i * env["chunk"]!.GetValue<int>(), p["offset"]!.GetValue<int>());
            buf.AddRange(part);
        }
        return buf.ToArray();
    }

    static string Gunzip(byte[] d)
    {
        using var gz = new GZipStream(new MemoryStream(d), CompressionMode.Decompress);
        return new StreamReader(gz).ReadToEnd();
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(19_288)]
    [InlineData(62_000)]
    [InlineData(400_000)]
    public void Wrap_and_pull_seq_pieces_roundtrips_with_hash(int size)
    {
        var rnd = new Random(size);
        var bytes = new byte[size]; rnd.NextBytes(bytes); // JPEG jaisa, compress nahi hota
        var json = new JsonObject { ["base64"] = Convert.ToBase64String(bytes) }.ToJsonString();
        var env = BigStore.Wrap(json);
        Assert.True(env.ToJsonString().Length < 400, "lifafa chhota rahe");
        var data = Pull(env, BigStore.Piece);
        Assert.Equal(env["sha256"]!.GetValue<string>(), BigStore.Hex(SHA256.HashData(data)));
        Assert.Equal(json, Gunzip(data));
    }

    [Fact]
    public void Missing_piece_can_be_refetched_in_small_sub_parts()
    {
        var bytes = new byte[20_000]; new Random(3).NextBytes(bytes);
        var env = BigStore.Wrap(Convert.ToBase64String(bytes));
        var id = env["_big"]!.GetValue<string>();
        var whole = Convert.FromBase64String(BigStore.Piece(new JsonObject { ["id"] = id, ["seq"] = 2 })["b64"]!.GetValue<string>());
        var sub = new List<byte>();
        while (sub.Count < whole.Length)
        {
            var p = BigStore.Piece(new JsonObject { ["id"] = id, ["seq"] = 2, ["sub"] = sub.Count, ["len"] = 768 });
            var part = Convert.FromBase64String(p["b64"]!.GetValue<string>());
            Assert.True(p.ToJsonString().Length < 1369, "chhota hissa 1,369 B se chhota JSON");
            sub.AddRange(part);
        }
        Assert.Equal(whole, sub.ToArray());
    }

    [Fact]
    public void Legacy_offset_len_still_works_for_old_helper()
    {
        var rb = new byte[5000]; new Random(9).NextBytes(rb); var env = BigStore.Wrap(Convert.ToBase64String(rb));
        var p = BigStore.Piece(new JsonObject { ["id"] = env["_big"]!.GetValue<string>(), ["offset"] = 0, ["len"] = 100 });
        Assert.Equal(0, p["offset"]!.GetValue<int>());
        Assert.Equal(100, Convert.FromBase64String(p["b64"]!.GetValue<string>()).Length);
    }

    [Fact]
    public void Expired_or_unknown_id_is_clear_error()
    {
        var e = Assert.Throws<CommandError>(() => BigStore.Piece(new JsonObject { ["id"] = "nahi", ["seq"] = 0 }));
        Assert.Equal("big_expired", e.Code);
    }

    [Fact]
    public void Small_results_stay_inline_big_ones_wrap()
    {
        Assert.Null(BigStore.MaybeWrap(new JsonObject { ["a"] = 1 }, JsonValue.Create(true))["_big"]);
        Assert.NotNull(BigStore.MaybeWrap(new JsonObject { ["a"] = new string('z', 2000) }, JsonValue.Create(true))["_big"]);
        Assert.Null(BigStore.MaybeWrap(new JsonObject { ["a"] = new string('z', 2000) }, null)["_big"]); // purana helper
        Assert.Null(BigStore.MaybeWrap(new JsonObject { ["a"] = new string('z', 2000) }, JsonValue.Create("relay"))["_big"]);
    }

    [Fact]
    public void Pipeline_dedupes_write_by_rid_and_outcome_reports()
    {
        var runs = 0;
        var writes = new HashSet<string> { "shell" };
        JsonNode Run(string c, JsonObject a, string ag) { runs++; return new JsonObject { ["stdout"] = "ok" }; }
        var rid = "rid-" + Guid.NewGuid().ToString("N")[..12];
        Pipeline.Execute("shell", new JsonObject { ["_rid"] = rid }, writes, Run);
        var dup = (JsonObject)Pipeline.Execute("shell", new JsonObject { ["_rid"] = rid }, writes, Run);
        Assert.Equal(1, runs);
        Assert.True(dup["duplicate"]!.GetValue<bool>());
        var q = (JsonObject)Pipeline.Execute("outcome", new JsonObject { ["rid"] = rid }, writes, Run);
        Assert.Equal("sent", q["outcome"]!.GetValue<string>());
        Assert.Equal("ok", q["result"]!["stdout"]!.GetValue<string>());
        var unk = (JsonObject)Pipeline.Execute("outcome", new JsonObject { ["rid"] = "kabhi-nahi-bheja" }, writes, Run);
        Assert.Equal("not_sent", unk["outcome"]!.GetValue<string>());
    }

    [Fact]
    public void Pipeline_runs_each_command_as_its_own_agent_in_parallel()
    {
        var seen = new System.Collections.Concurrent.ConcurrentBag<(string Want, string Got)>();
        Parallel.For(0, 50, i =>
        {
            var name = "Agent" + (i % 5);
            Pipeline.Execute("plan", new JsonObject { ["_agent"] = name }, new HashSet<string>(), (c, a, ag) =>
            {
                Thread.Sleep(2);
                seen.Add((name, Agents.Current));
                return new JsonObject();
            });
        });
        Assert.All(seen, s => Assert.Equal(s.Want, s.Got));
    }
}

public class AgentTests
{
    [Fact]
    public void Plans_of_different_agents_do_not_overwrite_each_other()
    {
        Agents.Reset();
        Agents.SetPlan("A", "goal A", "doing A", null, "next A", null);
        Agents.SetPlan("B", "goal B", "doing B", null, null, null);
        Agents.SetPlan("C", null, "doing C", null, null, null);
        Assert.Equal("doing A", Agents.Get("A")!.Doing);
        Assert.Equal("goal B", Agents.Get("B")!.Goal);
        Assert.Equal(3, Agents.Active().Count);
        var board = Agents.BoardJson("B");
        Assert.Equal(3, board["agents"]!.AsArray().Count);
    }

    [Fact]
    public void Task_list_per_agent_with_done_count()
    {
        Agents.Reset();
        Agents.SetTasks("A", new[] { ("pehla", true), ("dusra", false), ("teesra", false) });
        Agents.SetTasks("B", new[] { ("alag", false) });
        var board = Agents.BoardJson("A");
        var a = board["agents"]!.AsArray().Select(n => n!.AsObject())
            .First(x => x["agent"]!.GetValue<string>() == "A");
        Assert.Equal(3, a["tasks_total"]!.GetValue<int>());
        Assert.Equal(1, a["tasks_done"]!.GetValue<int>());
        Assert.Equal(1, Agents.Get("B")!.Tasks.Count);
        Agents.ClearPlan("A");
        Assert.Empty(Agents.Get("A")!.Tasks);
    }

    [Fact]
    public void Owner_can_pause_one_agent_others_continue()
    {
        Agents.Reset();
        Agents.Touch("A"); Agents.Touch("B");
        Agents.SetPaused("A", true);
        Assert.True(Agents.IsPaused("A"));
        Assert.False(Agents.IsPaused("B"));
        Agents.TogglePaused("A");
        Assert.False(Agents.IsPaused("A"));
    }

    [Fact]
    public void Lease_blocks_second_writer_with_clear_message_and_expires()
    {
        WindowLeases.Reset();
        var now = DateTime.UtcNow;
        WindowLeases.Now = () => now;
        try
        {
            WindowLeases.Claim(42, "A", "Notepad");
            WindowLeases.Claim(42, "A", "Notepad"); // apni lease taaza
            var e = Assert.Throws<CommandError>(() => WindowLeases.Claim(42, "B", "Notepad"));
            Assert.Equal("LEASE_BUSY", e.Code);
            Assert.Contains("lease dusre ke paas hai", e.Message);
            Assert.Equal("A", e.Data2!["holder"]!.GetValue<string>());
            WindowLeases.Claim(43, "B", "Chrome"); // dusri window chalegi
            now = now.AddSeconds(21);
            WindowLeases.Claim(42, "B", "Notepad"); // khatam lease
            Assert.Equal("B", WindowLeases.Holder(42));
        }
        finally { WindowLeases.Now = () => DateTime.UtcNow; WindowLeases.Reset(); }
    }

    [Fact]
    public void Takeover_pauses_only_for_real_owner_click_on_leased_window()
    {
        Func<long, string?> holder = h => h == 7 ? "A" : null;
        Assert.Equal("A", Takeover.AgentToPause(false, 7, holder));
        Assert.Null(Takeover.AgentToPause(true, 7, holder));  // agent ka apna (injected) click
        Assert.Null(Takeover.AgentToPause(false, 8, holder)); // bina lease wali window
    }

    [Fact]
    public void Lock_blocks_other_writer_until_unlock_or_expiry()
    {
        WindowLocks.Reset();
        var now = DateTime.UtcNow;
        WindowLocks.Now = () => now;
        try
        {
            var r = WindowLocks.Acquire(42, "A", "Notepad", 30);
            Assert.False(r.Renewed);
            Assert.Equal(1800, r.SecondsLeft);
            WindowLocks.Check(42, "A", "Notepad"); // malik likh sakta hai
            var e = Assert.Throws<CommandError>(() => WindowLocks.Check(42, "B", "Notepad"));
            Assert.Equal("LOCKED_BY_OTHER", e.Code);
            Assert.Equal("A", e.Data2!["holder"]!.GetValue<string>());
            Assert.Throws<CommandError>(() => WindowLocks.Acquire(42, "B", "Notepad"));
            Assert.Throws<CommandError>(() => WindowLocks.Release(42, "B", "Notepad")); // dusra na khole
            WindowLocks.Acquire(43, "B", "Chrome"); // dusri window chalegi
            Assert.True(WindowLocks.Acquire(42, "A", "Notepad").Renewed); // apna renew
            Assert.True(WindowLocks.Release(42, "A", "Notepad"));
            Assert.False(WindowLocks.Release(42, "A", "Notepad")); // lock tha hi nahi
            WindowLocks.Acquire(42, "A", "Notepad", 1);
            now = now.AddMinutes(2);
            WindowLocks.Check(42, "B", "Notepad"); // khatam lock: raasta khula
            Assert.Null(WindowLocks.Holder(42));
            Assert.Single(WindowLocks.Snapshot()); // sirf Chrome wala bacha
        }
        finally { WindowLocks.Now = () => DateTime.UtcNow; WindowLocks.Reset(); }
    }

    [Fact]
    public void Foreground_guard_blocks_only_while_owner_recently_active()
    {
        Assert.True(ForegroundGuard.OwnerBusy(0));
        Assert.True(ForegroundGuard.OwnerBusy(2999));
        Assert.False(ForegroundGuard.OwnerBusy(3000));
        Assert.False(ForegroundGuard.OwnerBusy(-1)); // kabhi dikha nahi: rok nahi
        Assert.True(ForegroundGuard.OwnerBusy(5000, 10000));
        Assert.False(ForegroundGuard.OwnerBusy(100, 0));
    }
}

public class OcrAndLayoutTests
{
    static OcrGrouping.Word W(string t, int x, int w = 40, bool boxed = false) => new(t, new Rectangle(x, 10, w, 14), boxed);

    [Fact]
    public void Pause_button_is_not_merged_with_icon_glyphs()
    {
        var g = OcrGrouping.GroupLine(new[] { W("Pause", 100, 40, true), W("aQ", 146, 14), W("lii", 166, 12) });
        Assert.Contains(g, x => x.Text == "Pause" && x.Kind == "box");
        Assert.DoesNotContain(g, x => x.Text.Contains("Pause") && x.Text.Length > 5);
        Assert.All(g.Where(x => x.Text != "Pause"), x => Assert.Equal("icon?", x.Kind));
    }

    [Fact]
    public void Words_of_one_label_stay_together()
    {
        var g = OcrGrouping.GroupLine(new[] { W("Save", 10), W("as", 54, 16), W("File", 300) });
        Assert.Contains(g, x => x.Text == "Save as");
        Assert.Contains(g, x => x.Text == "File");
    }

    [Fact]
    public void Similarity_tolerates_ocr_noise_but_rejects_other_text()
    {
        Assert.True(OcrGrouping.Similarity("Pause", "Pause") > 0.99);
        Assert.True(OcrGrouping.Similarity("Pau5e", "Pause") >= 0.7);
        Assert.True(OcrGrouping.Similarity("Update", "Pause") < 0.7);
    }

    [Fact]
    public void Tiny_tree_detects_frame_only_uwp()
    {
        var frame = new[] { "@e1 [button] \"Minimize\" tap", "@e2 [button] \"Maximize\" tap", "@e3 [button] \"Close\" tap", "@e4 [menuitem] \"System\" tap", "@e5 [text] \"Calculator\"" };
        Assert.True(TreeHeuristics.IsTiny(frame, "Calculator"));
        Assert.False(TreeHeuristics.IsTiny(frame.Concat(new[] { "@e6 [button] \"Seven\" tap", "@e7 [button] \"Plus\" tap", "@e8 [button] \"Equals\" tap" }).ToList(), "Calculator"));
        Assert.False(TreeHeuristics.HasEditor(frame));
    }

    [Theory]
    [InlineData(1, "grid")] [InlineData(3, "grid")] [InlineData(5, "grid")] [InlineData(6, "rows")] [InlineData(4, "cols")]
    public void Tile_equal_no_overlap_and_keeps_owner_window(int n, string mode)
    {
        var work = new Rectangle(0, 0, 1920, 1040);
        var keep = new Rectangle(1300, 0, 620, 1040); // malik ki chat daayein
        var r = TileLayout.Compute(work, n, keep, mode);
        Assert.Equal(n, r.Count);
        Assert.All(r, x => Assert.False(x.IntersectsWith(keep)));
        Assert.All(r, x => Assert.True(work.Contains(x)));
        Assert.Single(r.Select(x => (x.Width, x.Height)).Distinct());
        for (var i = 0; i < n; i++) for (var j = i + 1; j < n; j++) Assert.False(r[i].IntersectsWith(r[j]));
    }
}
