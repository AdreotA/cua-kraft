using System.Text.Json.Nodes;
using Xunit;

namespace Kraft.Tests;

/// Decisions behind the findings of late December 2026 (the window side is in tests/Kraft.Engine.Tests/ClassicWindowTests.cs).
public class FindingsDec25Tests
{
    static JsonNode Json(string s) => JsonNode.Parse("[" + s + "]")[0];

    [Theory]
    [InlineData("300", 300L)]
    [InlineData("\"300\"", 300L)]
    [InlineData("\" -7 \"", -7L)]
    [InlineData("50.0", 50L)]
    [InlineData("4294967296", 4294967296L)]
    [InlineData("50.5", null)]
    [InlineData("\"many\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"1,000\"", null)]
    [InlineData("1e40", null)]
    [InlineData("true", null)]
    [InlineData("null", null)]
    [InlineData("[1]", null)]
    [InlineData("{\"a\":1}", null)]
    public void WholeNumbersAlsoAsText(string json, long? expected) => Assert.Equal(expected, Decide.ArgLong(Json(json)));

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", true)]
    [InlineData("\"False\"", false)]
    [InlineData("\"maybe\"", null)]
    [InlineData("1", null)]
    [InlineData("null", null)]
    public void TruthValuesAlsoAsText(string json, bool? expected) => Assert.Equal(expected, Decide.ArgBool(Json(json)));

    [Theory]
    [InlineData("\"1157\"", "1157")]
    [InlineData("1157", "1157")]
    [InlineData("true", null)]
    [InlineData("[\"a\"]", null)]
    [InlineData("null", null)]
    public void ANumberCountsAsItsText(string json, string expected) => Assert.Equal(expected, Decide.ArgText(Json(json)));

    [Fact]
    public void ValuesBuiltInCodeWorkLikeParsedOnes()
    {
        Assert.Equal(7L, Decide.ArgLong(JsonValue.Create(7)));
        Assert.Equal(7L, Decide.ArgLong(JsonValue.Create(7L)));
        Assert.Equal("7", Decide.ArgText(JsonValue.Create(7)));
        Assert.True(Decide.ArgBool(JsonValue.Create(true)));
    }

    [Theory]
    [InlineData("\"s3cret\"", "text")]
    [InlineData("12", "a number")]
    [InlineData("false", "true/false")]
    [InlineData("[]", "a list")]
    [InlineData("{}", "an object")]
    public void TheMessageNamesTheKindNeverTheValue(string json, string expected) => Assert.Equal(expected, Decide.ArgKind(Json(json)));

    /// "secret" given as text must mask like the truth value: the tool accepts both.
    [Theory]
    [InlineData("true")]
    [InlineData("\"true\"")]
    [InlineData("\"True\"")]
    public void SecretAsTextMasksToo(string flag)
    {
        var args = Json("{\"action\":\"set_value\",\"note\":\"hunter22\",\"secret\":" + flag + "}").AsObject();
        Assert.DoesNotContain("hunter22", Log.Redact(args));
        Assert.Equal(new[] { "hunter22" }, Log.SecretValues(args));   // not the flag itself: every "true" would vanish from the log
        Assert.False(RecordText.TextShown(args, null, true));
    }

    [Fact]
    public void ACaptionWithANumericSelectorDoesNotFail() =>
        Assert.Contains("1157", RecordText.Caption("act", Json("{\"action\":\"invoke\",\"target\":{\"aid\":1157}}").AsObject(), null, true));

    [Theory]
    [InlineData("menu", "{\"path\":[\"File\",1]}", "File › 1")]
    [InlineData("launch", "{\"name\":7}", "7")]
    [InlineData("act", "{\"action\":\"set_value\",\"text\":true}", "Value")]
    public void ACaptionWithANumberDoesNotFail(string tool, string args, string expected) =>
        Assert.Contains(expected, RecordText.Caption(tool, Json(args).AsObject(), null, true), System.StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void SystemMenuIsRecognisedByItsCommands()
    {
        Assert.True(Decide.IsSystemMenu(new uint[] { 0xF120, 0xF010, 0xF000, 0xF020, 0xF030, 0, 0xF060 }));
        Assert.True(Decide.IsSystemMenu(new uint[] { 0xF010, 0xF060 }));                 // dialog: Move, Close
        Assert.False(Decide.IsSystemMenu(new uint[] { 1, 2, 3 }));
        Assert.False(Decide.IsSystemMenu(new uint[] { 0xF060, 40001 }));                 // own menu that reuses Close
        Assert.False(Decide.IsSystemMenu(System.Array.Empty<uint>()));
    }

    [Theory]
    [InlineData("TitleBar", 0, true)]
    [InlineData("Window", 1, true)]
    [InlineData("Pane", 2, true)]        // self-drawn caption
    [InlineData("TreeItem", 1, false)]
    [InlineData("ListItem", 0, false)]
    public void OnlyTheTitleBarOwnsTheSystemMenu(string role, long hit, bool expected) => Assert.Equal(expected, Decide.OwnsSystemMenu(role, hit));

    [Theory]
    [InlineData("ListViewItem-0", 0)]
    [InlineData("ListViewItem-1234", 1234)]
    [InlineData("ListViewItem-", -1)]
    [InlineData("ListViewItem--1", -1)]
    [InlineData("ListViewSubItem-3", -1)]
    [InlineData(null, -1)]
    public void ARowElementKnowsItsRow(string aid, int expected) => Assert.Equal(expected, Decide.ListViewRowOf(aid));

    [Theory]
    [InlineData("MenuItem", false, true)]
    [InlineData("StatusBar", true, true)]    // MFC explains the highlighted entry there
    [InlineData("StatusBar", false, false)]
    [InlineData("Text", true, false)]
    public void WhatAnOpenMenuChangesDoesNotCount(string role, bool win32, bool expected) => Assert.Equal(expected, Decide.ChangesWithMenu(role, win32));

    [Theory]
    [InlineData(1, "time", null, true)]
    [InlineData(1, null, "0x80131505", true)]
    [InlineData(1, null, "0x80070005", false)]   // refused, not late
    [InlineData(1, null, null, false)]           // a window without content
    [InlineData(3, "time", null, false)]
    public void OnlyAReadWithoutAnyControlFallsBack(int nodes, string trunc, string rootErr, bool expected) =>
        Assert.Equal(expected, Decide.OnlyRootInTime(nodes, trunc, rootErr));

    [Theory]
    [InlineData("auto", 0, true, true)]
    [InlineData("auto", 0, false, false)]
    [InlineData("screen", 0, true, false)]
    [InlineData("printwindow", 0, true, false)]
    public void ALockedScreenSwitchesOnlyTheAutomaticCapture(string method, int state, bool locked, bool expected) =>
        Assert.Equal(expected, Decide.PreferWindowCapture(method, state, locked));
}
