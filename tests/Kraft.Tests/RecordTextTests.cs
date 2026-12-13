using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Action recorder: captions, what text may be shown, and the report.
public class RecordTextTests
{
    static JsonObject O(string json) => JsonNode.Parse(json).AsObject();

    [Fact]
    public void InvokeCaptionNamesRoleAndName()
    {
        var res = O("{\"effect\":\"window_opened\",\"target\":{\"role\":\"Button\",\"name\":\"Next >\"}}");
        Assert.Equal("Invoke Button \"Next >\"", RecordText.Caption("act", O("{\"action\":\"invoke\",\"target\":\"e4\"}"), res, "en", true));
        Assert.Equal("Klick auf Schaltfläche „Next >“", RecordText.Caption("act", O("{\"action\":\"invoke\",\"target\":\"e4\"}"), res, "de", true));
    }

    [Fact]
    public void SetValueShowsTextOnlyWhenAllowed()
    {
        var a = O("{\"action\":\"set_value\",\"target\":{\"name\":\"Server\"},\"text\":\"srv01\"}");
        var res = O("{\"target\":{\"role\":\"Edit\",\"name\":\"Server\",\"value\":\"srv01\"}}");
        Assert.Contains("srv01", RecordText.Caption("act", a, res, "en", true));
        Assert.DoesNotContain("srv01", RecordText.Caption("act", a, res, "en", false));
    }

    // A secret must never reach a caption, whatever show_text says.
    [Fact]
    public void SecretTextNeverInCaption()
    {
        var a = O("{\"action\":\"set_value\",\"target\":{\"name\":\"Password\"},\"text\":\"Hunter2!x\",\"secret\":true}");
        var c = RecordText.Caption("act", a, O("{\"target\":{\"role\":\"Edit\",\"name\":\"Password\"}}"), "de", true);
        Assert.DoesNotContain("Hunter2", c);
        Assert.Contains("Geheimen Wert", c);
        Assert.False(RecordText.TextShown(a, null, true));
    }

    // A password field (value reported as ***) hides typed text even without secret:true.
    [Fact]
    public void PasswordFieldHidesTextWithoutSecretFlag()
    {
        var a = O("{\"action\":\"type\",\"target\":\"e9\",\"text\":\"Hunter2!x\"}");
        var res = O("{\"target\":{\"role\":\"Edit\",\"name\":\"PIN\",\"value\":\"***\"}}");
        Assert.False(RecordText.TextShown(a, res, true));
        Assert.DoesNotContain("Hunter2", RecordText.Caption("act", a, res, "en", true));
        // Masked by the field, not flagged secret by the caller: say the text is hidden, do not call it a secret.
        var sv = O("{\"action\":\"set_value\",\"target\":\"e9\",\"text\":\"Microsoft\"}");
        Assert.Equal("Wert in Feld „PIN“ eingetragen (nicht angezeigt)", RecordText.Caption("act", sv, res, "de", true));
    }

    // A failed set_value has no result: it might have been a password field, so the text stays hidden.
    [Fact]
    public void FailedSetValueHidesText()
    {
        var a = O("{\"action\":\"set_value\",\"target\":{\"role\":\"Edit\",\"name\":\"PIN\"},\"text\":\"Hunter2!x\"}");
        Assert.False(RecordText.TextShown(a, null, true));
        Assert.DoesNotContain("Hunter2", RecordText.Caption("act", a, null, "en", true));
        Assert.True(RecordText.TextShown(a, O("{\"target\":{\"role\":\"Edit\",\"value\":\"x\"}}"), true));
    }

    [Fact]
    public void MarkdownEscapesForeignHtml()
    {
        var st = RecordText.StepFrom(O("{\"step\":1,\"time\":\"10:00:00\",\"tool\":\"close\",\"caption\":\"Close window \\\"<img src=x onerror=alert(1)>\\\"\",\"ok\":true}"));
        var md = RecordText.Markdown("t", "en", "x", new[] { st });
        Assert.DoesNotContain("<img", md);
        Assert.Contains("&lt;img", md);
    }

    // close reports no title of its own; the recorder passes the title it looked up before the window closed.
    [Fact]
    public void CloseCaptionUsesWindowTitle()
    {
        var a = O("{\"window\":1704666}");
        Assert.Equal("Fenster „Find Certificates“ geschlossen", RecordText.Caption("close", a, O("{\"effect\":\"window_closed\"}"), "de", true, "Find Certificates"));
        Assert.Equal("Close window \"1704666\"", RecordText.Caption("close", a, null, "en", true));
        Assert.Equal("erledigt", RecordText.EffectLabel(null, null, "de"));
        Assert.Equal("Fehler: nicht gefunden", RecordText.EffectLabel(null, "not_found", "de"));
        Assert.Equal("error: not_found", RecordText.EffectLabel(null, "not_found", "en"));
        Assert.Equal("Fehler: odd_code", RecordText.EffectLabel(null, "odd_code", "de"));
    }

    [Fact]
    public void MenuCaptionJoinsPath()
    {
        var a = O("{\"window\":1,\"path\":[\"Action\",\"All Tasks\",\"Export...\"]}");
        Assert.Equal("Menu: Action › All Tasks › Export...", RecordText.Caption("menu", a, null, "en", true));
        var c = O("{\"window\":1,\"context\":{\"name\":\"localhost\"},\"path\":[\"Properties\"]}");
        Assert.Equal("Kontextmenü von „localhost“: Properties", RecordText.Caption("menu", c, null, "de", true));
    }

    [Fact]
    public void VerifyCaptionCountsConditions()
    {
        var res = O("{\"ok\":false,\"failed\":1,\"checks\":[{\"index\":0,\"ok\":true},{\"index\":1,\"ok\":false}]}");
        Assert.Equal("Check: 1 of 2 conditions met", RecordText.Caption("verify", O("{}"), res, "en", true));
        Assert.Equal("Prüfung: 1 von 2 Bedingungen erfüllt", RecordText.Caption("verify", O("{}"), res, "de", true));
        Assert.Equal("error", RecordText.Severity(true, "verify_failed"));
        Assert.True(RecordText.Records("verify"));
        Assert.False(RecordText.Records("read"));
    }

    [Fact]
    public void OnlyChangingPassthroughToolsAreRecorded()
    {
        Assert.True(RecordText.RecordPass("click"));
        Assert.True(RecordText.RecordPass("type_text"));
        Assert.False(RecordText.RecordPass("get_window_state"));
        Assert.False(RecordText.RecordPass("list_windows"));
        Assert.False(RecordText.RecordPass("zoom"));
    }

    [Theory]
    [InlineData("Zertifikat exportieren (Schritt 2)", "zertifikat-exportieren-schritt-2")]
    [InlineData("Größe ändern", "grosse-andern")]
    [InlineData("  ", "")]
    [InlineData("../../etc", "etc")]
    public void SlugIsSafeForFolderNames(string label, string slug) => Assert.Equal(slug, RecordText.Slug(label));

    [Fact]
    public void SeverityFromOutcome()
    {
        Assert.Equal("ok", RecordText.Severity(true, "changed"));
        Assert.Equal("warn", RecordText.Severity(true, "unchanged"));
        Assert.Equal("error", RecordText.Severity(false, null));
    }

    // The report escapes everything that comes from windows (titles, names, errors).
    [Fact]
    public void HtmlEscapesWindowTexts()
    {
        var steps = new List<RecordText.Step>
        {
            new() { N = 1, Time = "10:00:00", Caption = "Invoke Button \"<script>x</script>\"", Ok = false, Code = "not_found",
                    Error = "<b>bad</b>", Window = "A & B", Before = "step-0001-before.jpg" },
        };
        var html = RecordText.Html("T<1>", "en", "2026-12-13 10:00:00", null, "PC", steps);
        Assert.DoesNotContain("<script>x", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("A &amp; B", html);
        Assert.Contains("1 error", html);
        Assert.Contains("step-0001-before.jpg", html);
        Assert.Contains("no image", html);   // missing after image
    }

    [Fact]
    public void MarkdownUsesAfterImage()
    {
        var steps = new List<RecordText.Step> { new() { N = 2, Time = "10:01:00", Caption = "Menu: File", Ok = true, Effect = "menu_opened",
                                                        Before = "step-0002-before.jpg", After = "step-0002-after.jpg" } };
        var md = RecordText.Markdown("Demo", "de", "2026-12-13", steps);
        Assert.Contains("## 2. Menu: File", md);
        Assert.Contains("(step-0002-after.jpg)", md);
        Assert.Contains("Menü geöffnet", md);
    }

    [Fact]
    public void StepFromReadsStoredEntry()
    {
        var e = O("{\"step\":3,\"time\":\"10:02:00\",\"tool\":\"act\",\"caption\":\"c\",\"ok\":true,\"effect\":\"changed\",\"ms\":120," +
                  "\"window\":{\"title\":\"W\",\"process\":\"p.exe\"},\"images\":{\"before\":\"b.jpg\",\"after\":null}}");
        var s = RecordText.StepFrom(e);
        Assert.Equal(3, s.N);
        Assert.Equal("W", s.Window);
        Assert.Equal("b.jpg", s.Before);
        Assert.Null(s.After);
        Assert.Equal(120, s.Ms);
    }
}
