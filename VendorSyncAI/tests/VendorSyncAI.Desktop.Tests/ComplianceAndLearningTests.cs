using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VendorSyncAI.Storage;
using Xunit;

namespace VendorSyncAI.Desktop.Tests;

public sealed class ComplianceAndLearningTests
{
    [Theory]
    [InlineData("36AABCV4821K1Z5", "Telangana", true)]
    [InlineData("27AABCU9603R1ZM", "Maharashtra", true)]
    [InlineData("29ABCDE1234F1Z5", "Karnataka", true)]
    [InlineData("36aabcv4821k1z5", "Telangana", false)]
    [InlineData("36 AABCV4821K1Z5", "Telangana", false)]
    [InlineData("36AABCV4821K", "Telangana", false)]
    public void GstinFormatAndStateCodeValidation(string gstin, string expectedState, bool expectedValid)
    {
        Assert.Equal(expectedValid, ComplianceGuard.IsValidGstin(gstin));
        Assert.Equal(expectedState, ComplianceGuard.LookupGstState(gstin));
    }

    [Fact]
    public void GstinPanConsistencyFlagsMismatchAsHighRisk()
    {
        var okReport = ComplianceGuard.Evaluate(
            new Dictionary<string, string> { ["gstin"] = "36AABCV4821K1Z5", ["pan"] = "AABCV4821K" },
            []);
        Assert.False(okReport.HasHighRisk);
        Assert.Contains(okReport.Findings, f => f.Code == "gstin_pan_match" && f.Severity == ComplianceSeverity.Verified);

        var mismatchReport = ComplianceGuard.Evaluate(
            new Dictionary<string, string> { ["gstin"] = "36AABCV4821K1Z5", ["pan"] = "XYZAB9999C" },
            []);
        Assert.True(mismatchReport.HasHighRisk);
        Assert.Contains(mismatchReport.Findings, f => f.Code == "gstin_pan_mismatch" && f.Severity == ComplianceSeverity.HighRisk && f.RequiresAcknowledgement);

        var einReport = ComplianceGuard.Evaluate(
            new Dictionary<string, string> { ["pan"] = "12-3456789" },
            []);
        Assert.False(einReport.HasHighRisk);
        Assert.Contains(einReport.Findings, f => f.Code == "tax_id_ein" && f.Severity == ComplianceSeverity.Warning);
    }

    [Theory]
    [InlineData("HDFC0000512", true)]
    [InlineData("SBIN0001234", true)]
    [InlineData("ICIC0TREA00", true)]
    [InlineData("hdfc0000512", false)]
    [InlineData("HDFC1000512", false)]
    [InlineData("HDFC 0000512", false)]
    [InlineData("HDFC00005", false)]
    public void IfscFormatValidation(string ifsc, bool expectedValid)
    {
        Assert.Equal(expectedValid, ComplianceGuard.IsValidIfsc(ifsc));
        var report = ComplianceGuard.Evaluate(new Dictionary<string, string> { ["ifsc_code"] = ifsc }, []);
        if (expectedValid)
            Assert.Contains(report.Findings, f => f.Code == "ifsc_valid" && f.Severity == ComplianceSeverity.Verified);
        else
            Assert.Contains(report.Findings, f => f.Code == "ifsc_format" && f.Severity == ComplianceSeverity.Warning);
    }

    [Fact]
    public void BankAndGstinChangeRaisesHighRiskDiscrepancyWithMaskedDigits()
    {
        var priorHistory = new[]
        {
            new HindsightMemoryItem(
                "doc1", "bank_account_number = 50200048192734", HindsightLayers.FormFact,
                "hindsight_cloud", "bank_account_number", "50200048192734",
                UpdatedAtUtc: DateTimeOffset.UtcNow.AddDays(-2), DocumentId: "vendorsyncai-form-bank_account_number"),
            new HindsightMemoryItem(
                "doc2", "gstin = 36AABCV4821K1Z5", HindsightLayers.FormFact,
                "hindsight_cloud", "gstin", "36AABCV4821K1Z5",
                UpdatedAtUtc: DateTimeOffset.UtcNow.AddDays(-2), DocumentId: "vendorsyncai-form-gstin")
        };

        var report = ComplianceGuard.Evaluate(
            new Dictionary<string, string>
            {
                ["bank_account_number"] = "50200099998888",
                ["gstin"] = "27AABCV4821K1Z9"
            },
            priorHistory,
            coldRun: false);

        Assert.True(report.HasHighRisk);
        var bankAlert = Assert.Single(report.Findings, f => f.Code == "change_bank_account_number");
        Assert.Contains("HIGH RISK: Bank details changed", bankAlert.Title);
        Assert.DoesNotContain("50200048192734", bankAlert.Detail);
        Assert.DoesNotContain("50200099998888", bankAlert.Detail);
        Assert.Contains("2734", bankAlert.Detail);
        Assert.Contains("8888", bankAlert.Detail);
        Assert.True(bankAlert.RequiresAcknowledgement);

        var gstAlert = Assert.Single(report.Findings, f => f.Code == "change_gstin");
        Assert.Equal(ComplianceSeverity.HighRisk, gstAlert.Severity);

        // Cold Run bypasses discrepancy check against Hindsight history
        var coldReport = ComplianceGuard.Evaluate(
            new Dictionary<string, string> { ["bank_account_number"] = "50200099998888" },
            priorHistory,
            coldRun: true);
        Assert.False(coldReport.HasHighRisk);
    }

    [Fact]
    public async Task TeachByCorrectionProceduralRulesApplyAcrossUnseenPortalsAndColdRunBypasses()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "proc-test", null), tempDir.FullName);

            // Seed base facts from Portal A
            Assert.False(await client.RetainFormAnswerAsync("GSTIN", "gstin", "36AABCV4821K1Z5", "http://localhost:3010/kyc"));
            Assert.False(await client.RetainFormAnswerAsync("Bank IFSC", "ifsc_code", "hdfc 0000 512", "http://localhost:3010/kyc"));

            // Teach-by-Correction rules: unseen label "Tax Reg. No." -> gstin, format IFSC -> strip_spaces_and_uppercase
            Assert.Equal("strip_spaces_and_uppercase",
                ProceduralRuleTransforms.SuggestTransform("hdfc 0000 512", "HDFC0000512", "ifsc_code"));

            await client.RetainProceduralRuleAsync(
                ProceduralRuleTypes.FieldMappingRule,
                "Tax Reg. No.",
                "gstin",
                sourcePortal: "localhost:3010/kyc");

            await client.RetainProceduralRuleAsync(
                ProceduralRuleTypes.FormatPreference,
                "ifsc_code",
                "ifsc_code",
                formatTransform: "strip_spaces_and_uppercase",
                sourcePortal: "localhost:3010/kyc");

            // Cold Run MUST bypass both facts and learned rules
            var cold = await client.LookupFormFactsWithProvenanceAsync(["Tax Reg. No.", "Routing / Bank IFSC"], coldRun: true);
            Assert.Empty(cold);

            // Warm Run on unseen portal wording applies BOTH learned mapping rule and format transform!
            var warm = await client.LookupFormFactsWithProvenanceAsync(["Tax Reg. No.", "Bank IFSC"], coldRun: false);
            Assert.Equal("36AABCV4821K1Z5", warm["Tax Reg. No."].Value);
            Assert.Equal("LearnedRule", warm["Tax Reg. No."].SourceKind);
            Assert.Contains("Tax Reg. No.", warm["Tax Reg. No."].WhyProvenance);

            Assert.Equal("HDFC0000512", warm["Bank IFSC"].Value);
            Assert.Equal("LearnedRule", warm["Bank IFSC"].SourceKind);
            Assert.Contains("strip spaces", warm["Bank IFSC"].WhyProvenance, StringComparison.OrdinalIgnoreCase);
        }
        finally { tempDir.Delete(true); }
    }

    [Fact]
    public async Task DeleteCloudItemRemovesLocalMirrorFactAndQueuesCloudDelete()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        var handler = new StubCloudHandler();
        try
        {
            using var http = new HttpClient(handler);
            var cfg = new HindsightConfig("test-key-not-real-012345", "https://api.hindsight.test", "sync-del-bank", null);
            using var client = new HindsightClient(cfg, tempDir.FullName, http);

            // Retain a fact (writes both local mirror and stub cloud)
            Assert.True(await client.RetainFormAnswerAsync("Canary Project Code", "canary_project_code", "ORCHID-1234", "http://localhost:3010/kyc"));
            Assert.Contains(client.GetCachedItems(), i => i.Key == "canary_project_code");

            // Simulate deleting a Hindsight Cloud representation whose Id is a cloud GUID (NOT "fact:...")
            var cloudItem = new HindsightMemoryItem(
                Id: "bdca59f6-aaaa-bbbb-cccc-111122223333",
                Content: "Form answer: canary_project_code = ORCHID-1234.",
                Layer: HindsightLayers.FormFact,
                Source: "hindsight_cloud",
                Key: "canary_project_code",
                Value: "ORCHID-1234",
                DocumentId: "vendorsyncai-form-canary_project_code");

            Assert.True(await client.DeleteItemAsync(cloudItem));
            Assert.DoesNotContain(client.GetCachedItems(), i => i.Key == "canary_project_code");
            Assert.False(client.HasPendingDeletes);
            Assert.Contains(handler.DeletedPaths, p => p.EndsWith("/documents/vendorsyncai-form-canary_project_code", StringComparison.Ordinal));
        }
        finally { tempDir.Delete(true); }
    }

    [Fact]
    public void ParseSupplierPdfExtractsFieldsFromRealDemoPdfs()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        string gstPdf = Path.Combine(repoRoot!, "VENDORSYNC_AI", "data", "pdfs", "GST_Registration_VayuCloud.pdf");
        string chequePdf = Path.Combine(repoRoot!, "VENDORSYNC_AI", "data", "pdfs", "Cancelled_Cheque_VayuCloud.pdf");
        Assert.True(File.Exists(gstPdf));
        Assert.True(File.Exists(chequePdf));

        var gst = ComplianceGuard.ParseSupplierPdf(gstPdf);
        Assert.Equal("gst_certificate", gst.DocumentKind);
        Assert.Equal("36AABCV4821K1Z5", gst.Fields["gstin"]);
        Assert.Equal("AABCV4821K", gst.Fields["pan"]);
        Assert.DoesNotContain(gst.Findings, f => f.Severity == ComplianceSeverity.HighRisk);
        Assert.Contains(gst.Findings, f => f.Code == "gstin_pan_match");

        var cheque = ComplianceGuard.ParseSupplierPdf(chequePdf);
        Assert.Equal("bank_letter_or_cancelled_cheque", cheque.DocumentKind);
        Assert.Equal("50200048192734", cheque.Fields["bank_account_number"]);
        Assert.Equal("HDFC0000512", cheque.Fields["ifsc_code"]);
    }

    private static string? FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "VENDORSYNC_AI", "data", "pdfs")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private sealed class StubCloudHandler : HttpMessageHandler
    {
        public List<string> DeletedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (request.Method == HttpMethod.Delete)
            {
                DeletedPaths.Add(path);
                return Task.FromResult(JsonResponse(new { success = true }));
            }
            if (request.Method == HttpMethod.Put || request.Method == HttpMethod.Post)
                return Task.FromResult(JsonResponse(new { success = true }));
            return Task.FromResult(JsonResponse(new { banks = Array.Empty<object>(), items = Array.Empty<object>(), total = 0 }));
        }

        private static HttpResponseMessage JsonResponse(object payload) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
    }
}
