using System.Text.Json.Nodes;
using MangosSuperUI.Services.WorldPacks;
using Xunit;

namespace MangosSuperUI.Tests;

/// <summary>Quest guardrails on the server side (MSUIClient shared_docs/QUEST_TABLETOP.md §13.2): the C8 audit.</summary>
public sealed class WorldPackQuestGuardrailTests
{
    private static DocRow Doc(string kind, string key, JsonObject body) => new() { PackId = 3, Kind = kind, DocKey = key, Body = body.ToJsonString() };

    private static JsonObject Quest(uint entry, int prev) => new()
    {
        ["entry"] = entry, ["Title"] = $"Quest {entry}", ["Details"] = "d", ["Objectives"] = "o", ["PrevQuestId"] = prev,
    };

    private static List<AuditFinding> Run(params DocRow[] docs) => new WorldPackAudit(new()
    {
        Stock = _ => null, Built = _ => null, MapDirs = new(), Docs = docs.ToList(), Placements = new(),
    }).RunContent();

    [Fact] public void PrerequisiteLoopIsAnError()
    {
        var findings = Run(
            Doc("dbrow:quest_template", "7000010", Quest(7000010, 7000011)),
            Doc("dbrow:quest_template", "7000011", Quest(7000011, 7000010)));
        Assert.Equal(2, findings.Count(f => f.Check == "C8" && f.Severity == "error" && f.Message.Contains("loops back")));
    }

    private static DocRow Override(int pack, uint entry, JsonObject body) => new() { PackId = pack, Kind = "quest-override", DocKey = entry.ToString(), Body = body.ToJsonString() };

    [Fact] public void OverrideInstallsAtTheOverridePatchAndRetiredIsNeverOffered()
    {
        var o = WorldPackQuestOverrides.Parse("12", new JsonObject { ["entry"] = 12, ["Title"] = "The People's Militia", ["MinLevel"] = 9, ["patch"] = 3, ["retired"] = true });
        var row = WorldPackQuestOverrides.InstalledRow(o);
        Assert.Equal(WorldPackQuestOverrides.OverridePatch.ToString(), WorldPackContent.Scalar(row["patch"]!));
        Assert.Equal(WorldPackQuestOverrides.RetiredMinLevel.ToString(), WorldPackContent.Scalar(row["MinLevel"]!));
        Assert.False(row.ContainsKey("retired"));
    }

    [Fact] public void OverrideRefusesPackEntriesMismatchedKeysAndTwoPacks()
    {
        Assert.Throws<ArgumentException>(() => WorldPackQuestOverrides.Parse("7000010", new JsonObject { ["Title"] = "pack quest" }));
        Assert.Throws<ArgumentException>(() => WorldPackQuestOverrides.Parse("12", new JsonObject { ["entry"] = 13, ["Title"] = "x" }));
        Assert.Throws<ArgumentException>(() => WorldPackQuestOverrides.ReadDesired(new[]
        {
            Override(3, 12, new JsonObject { ["Title"] = "a" }), Override(4, 12, new JsonObject { ["Title"] = "b" }),
        }));
        Assert.Single(WorldPackQuestOverrides.ReadDesired(new[] { Override(3, 12, new JsonObject { ["Title"] = "a" }) }));
    }

    [Fact] public void PackExplorationTriggerMayCompleteAStockQuestButStockTriggersMayNot()
    {
        Assert.Equal("7100|12", WorldPackContent.RowKey("areatrigger_involvedrelation", new JsonObject { ["id"] = 7100, ["quest"] = 12 }));
        Assert.Throws<ArgumentException>(() => WorldPackContent.RowKey("areatrigger_involvedrelation", new JsonObject { ["id"] = 100, ["quest"] = 12 }));
    }

    private static JsonObject MoveBody(uint guid = 100, uint entry = 234) => new()
    {
        ["table"] = "creature", ["guid"] = guid, ["entry"] = entry, ["map"] = 0, ["x"] = 10.0, ["y"] = 20.0, ["z"] = 30.0, ["o"] = 1.0,
    };

    [Fact] public void SpawnMoveAcceptsStockSpawnsOnlyWithMatchingKeys()
    {
        Assert.Equal("creature:100", WorldPackSpawnOverrides.Parse("creature:100", MoveBody()).Key);
        Assert.Throws<ArgumentException>(() => WorldPackSpawnOverrides.Parse("creature:1600000", MoveBody(1_600_000)));
        Assert.Throws<ArgumentException>(() => WorldPackSpawnOverrides.Parse("creature:101", MoveBody()));
        Assert.Throws<ArgumentException>(() => WorldPackSpawnOverrides.ReadDesired(new[]
        {
            new DocRow { PackId = 3, Kind = "spawn-override", DocKey = "creature:100", Body = MoveBody().ToJsonString() },
            new DocRow { PackId = 4, Kind = "spawn-override", DocKey = "creature:100", Body = MoveBody().ToJsonString() },
        }));
    }

    [Fact] public void SpawnMoveCompareAndSwapRefusesOutsideChanges()
    {
        var want = WorldPackSpawnOverrides.Parse("creature:100", MoveBody(), 3);
        var row = new WorldPackSpawnOverrides.SpawnRow { Id = 234, Map = 0, X = 1, Y = 2, Z = 3 };
        WorldPackSpawnOverrides.CheckCurrent("creature:100", row, want, null);                       // first move: anywhere
        var saved = new WorldPackSpawnOverrides.Baseline { Tbl = "creature", Guid = 100, X = 1, Y = 2, Z = 3 };
        WorldPackSpawnOverrides.CheckCurrent("creature:100", row, want, saved);                      // at the original
        saved.Ix = 10; saved.Iy = 20; saved.Iz = 30;
        WorldPackSpawnOverrides.CheckCurrent("creature:100", new() { Id = 234, X = 10, Y = 20, Z = 30 }, want, saved);   // at ours
        Assert.Throws<InvalidOperationException>(() =>
            WorldPackSpawnOverrides.CheckCurrent("creature:100", new() { Id = 234, X = 99, Y = 2, Z = 3 }, want, saved)); // moved by someone else
        Assert.Throws<InvalidOperationException>(() =>
            WorldPackSpawnOverrides.CheckCurrent("creature:100", new() { Id = 999, X = 1, Y = 2, Z = 3 }, want, saved));  // another template now
        WorldPackSpawnOverrides.CheckCurrent("creature:100", new() { Id = 234, X = 10, Y = 20, Z = 30 }, null, saved);   // restore from ours
    }

    [Fact] public void TextRewriteIsForStockLinesWithMatchingKeysAndRefusesOutsideChanges()
    {
        var r = WorldPackTextOverrides.Parse("broadcast_text:100", new JsonObject { ["table"] = "broadcast_text", ["entry"] = 100, ["text"] = "Hello, $N." });
        Assert.Equal("broadcast_text:100", r.Key);
        Assert.Equal("quest_greeting:234:0", WorldPackTextOverrides.Parse("quest_greeting:234:0",
            new JsonObject { ["table"] = "quest_greeting", ["entry"] = 234, ["type"] = 0, ["text"] = "Hail." }).Key);
        Assert.Throws<ArgumentException>(() => WorldPackTextOverrides.Parse("broadcast_text:7000001", new JsonObject { ["table"] = "broadcast_text", ["entry"] = 7000001, ["text"] = "x" }));
        Assert.Throws<ArgumentException>(() => WorldPackTextOverrides.Parse("broadcast_text:101", new JsonObject { ["table"] = "broadcast_text", ["entry"] = 100, ["text"] = "x" }));
        var saved = new WorldPackTextOverrides.Baseline { RowKey = "broadcast_text:100", OriginalMale = "Old line.", Installed = "New line." };
        WorldPackTextOverrides.CheckCurrent("broadcast_text:100", new() { Male = "Old line." }, saved);
        WorldPackTextOverrides.CheckCurrent("broadcast_text:100", new() { Male = "New line." }, saved);
        Assert.Throws<InvalidOperationException>(() => WorldPackTextOverrides.CheckCurrent("broadcast_text:100", new() { Male = "Someone else's line." }, saved));
    }

    [Fact] public void PackNpcMayOwnItsQuestGreetingButNotAStockOne()
    {
        Assert.Equal("7000001|0", WorldPackContent.RowKey("quest_greeting", new JsonObject { ["entry"] = 7000001, ["type"] = 0, ["content_default"] = "Hi." }));
        Assert.Throws<ArgumentException>(() => WorldPackContent.RowKey("quest_greeting", new JsonObject { ["entry"] = 234, ["type"] = 0, ["content_default"] = "Hi." }));
    }

    [Fact] public void QuestResetIsOneRequestForAQuestThePackChanges()
    {
        var body = new JsonObject { ["entry"] = 12, ["scope"] = "log", ["requestId"] = "0123456789abcdef" };
        var r = WorldPackQuestResets.Parse("12", body, 3);
        Assert.Equal("quest = @Entry AND rewarded = 0", WorldPackQuestResets.Where("log"));
        Assert.Equal("quest = @Entry", WorldPackQuestResets.Where("all"));
        Assert.Throws<ArgumentException>(() => WorldPackQuestResets.Parse("13", body));
        Assert.Throws<ArgumentException>(() => WorldPackQuestResets.Parse("12", new JsonObject { ["entry"] = 12, ["scope"] = "some", ["requestId"] = "0123456789abcdef" }));
        Assert.Throws<InvalidOperationException>(() => WorldPackQuestResets.CheckOwned(r, Array.Empty<DocRow>()));
        WorldPackQuestResets.CheckOwned(r, new[] { new DocRow { PackId = 3, Kind = "quest-override", DocKey = "12", Body = "{}" } });
        Assert.Throws<InvalidOperationException>(() =>
            WorldPackQuestResets.CheckOwned(r, new[] { new DocRow { PackId = 4, Kind = "quest-override", DocKey = "12", Body = "{}" } }));
    }

    [Fact] public void StraightChainIsNotALoop()
    {
        var findings = Run(
            Doc("dbrow:quest_template", "7000010", Quest(7000010, 0)),
            Doc("dbrow:quest_template", "7000011", Quest(7000011, 7000010)),
            Doc("dbrow:quest_template", "7000012", Quest(7000012, -7000011)));
        Assert.DoesNotContain(findings, f => f.Message.Contains("loops back"));
    }
}
