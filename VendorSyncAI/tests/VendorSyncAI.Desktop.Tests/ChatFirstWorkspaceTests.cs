using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using VendorSyncAI.Desktop;
using VendorSyncAI.Storage;
using Xunit;

namespace VendorSyncAI.Desktop.Tests;

public sealed class ChatFirstWorkspaceTests
{
    private static Task OnDesktop(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var frame = new DispatcherFrame();
            _ = body().ContinueWith(t =>
            {
                if (t.IsFaulted) failure = t.Exception?.InnerException ?? t.Exception;
                frame.Continue = false;
            });
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
        return Task.CompletedTask;
    }

    [Fact]
    public Task MultiPersonDisambiguationNarrowsThreeCandidatesToOneAndAutoFills() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_disamb_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "disamb-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "rahul_sharma_vayucloud", FullName: "Rahul Sharma", CompanyLegalName: "VayuCloud",
                City: "Hyderabad", Email: "rahul@vayucloud.in", Phone: "9876543210", Gstin: "36AABCV4821K1Z5"));
            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "rahul_reddy_skygrid", FullName: "Rahul Reddy", CompanyLegalName: "SkyGrid",
                City: "Hyderabad", Email: "rahul@skygrid.in", Phone: "9876500001", Gstin: "36AABCS1111K1Z2"));
            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "rahul_verma_technova", FullName: "Rahul Verma", CompanyLegalName: "TechNova",
                City: "Bengaluru", Email: "rahul@technova.in", Phone: "9123400002", Gstin: "29AABCT2222K1Z8"));

            Dictionary<string, string>? filledFields = null;
            vm.IsChatBrowserOpen = true;
            vm.ChatBrowserFillDelegate = (fields, _) => { filledFields = fields; return Task.FromResult(fields.Count); };

            var run = new RunItem("disamb", "fixture", Guid.NewGuid());

            // Turn 1: "Rahul" -> 3 matches, asks differentiating city/company
            string? r1 = await vm.TryExecuteHindsightChatTurnAsync("Fill Rahul's details", run, CancellationToken.None);
            Assert.NotNull(r1);
            Assert.Contains("3 matches", r1);
            Assert.Contains("Rahul Sharma", r1);
            Assert.Contains("Rahul Reddy", r1);
            Assert.Contains("Rahul Verma", r1);
            Assert.Null(filledFields);
            Assert.True(vm.HasPendingDisambiguation);

            // Turn 2: "Hyderabad" -> narrows to 2 matches (Sharma & Reddy), still does NOT guess
            string? r2 = await vm.TryExecuteHindsightChatTurnAsync("Hyderabad", run, CancellationToken.None);
            Assert.NotNull(r2);
            Assert.Contains("2 matches", r2);
            Assert.Contains("Rahul Sharma", r2);
            Assert.Contains("Rahul Reddy", r2);
            Assert.DoesNotContain("TechNova", r2);
            Assert.Null(filledFields);
            Assert.True(vm.HasPendingDisambiguation);

            // Turn 3: "VayuCloud" -> narrows to 1 exact match (Rahul Sharma) and auto-fills!
            string? r3 = await vm.TryExecuteHindsightChatTurnAsync("VayuCloud", run, CancellationToken.None);
            Assert.NotNull(r3);
            Assert.Contains("Rahul Sharma", r3);
            Assert.False(vm.HasPendingDisambiguation);
            Assert.NotNull(filledFields);
            Assert.Equal("Rahul Sharma", filledFields!["full_name"]);
            Assert.Equal("VayuCloud", filledFields["company_legal_name"]);
            Assert.Equal("36AABCV4821K1Z5", filledFields["gstin"]);
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task CreateExcelAndAutoArrangeRawInfoSavesViaBackendContract() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_chatxl_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "chatxl-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            string expectedPath = Path.Combine(tempDir.FullName, "Vendors.xlsx");
            JsonObject? capturedFillBody = null;
            vm.BackendPost = (path, body, _) =>
            {
                var node = System.Text.Json.JsonSerializer.SerializeToNode(body)?.AsObject() ?? new JsonObject();
                if (path == "excel/create-blank")
                {
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true,
                        ["path"] = expectedPath,
                        ["headers"] = new JsonArray("Company Legal Name", "Primary Contact", "Email", "Phone", "GSTIN", "City")
                    });
                }
                if (path == "excel/fill")
                {
                    capturedFillBody = node;
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true,
                        ["row_index"] = 2,
                        ["cells_written"] = 5,
                        ["formulas_preserved"] = 1,
                        ["saved_path"] = expectedPath,
                        ["fallback_used"] = false
                    });
                }
                return Task.FromResult<JsonNode>(new JsonObject());
            };

            var run = new RunItem("xl", "fixture", Guid.NewGuid());
            string? createdReply = await vm.TryExecuteHindsightChatTurnAsync("Create an excel sheet called Vendors.xlsx", run, CancellationToken.None);
            Assert.NotNull(createdReply);
            Assert.Contains("Vendors.xlsx", createdReply);
            Assert.Equal(expectedPath, vm.ConnectedExcelPath);
            Assert.True(vm.HasConnectedExcel);

            // Raw natural message -> auto-arranged into structured columns + saved to Excel + retained in Hindsight!
            string? addReply = await vm.TryExecuteHindsightChatTurnAsync(
                "Add Ravi Kumar, phone 9876543210, email ravi@vayucloud.in, GSTIN 36ABCDE1234F1Z5, Hyderabad",
                run, CancellationToken.None);
            Assert.NotNull(addReply);
            Assert.Contains("Saved", addReply);
            Assert.Contains("Vendors.xlsx", addReply);
            Assert.NotNull(capturedFillBody);
            Assert.Equal("Ravi Kumar", capturedFillBody!["row"]!["full_name"]!.ToString());
            Assert.Equal("ravi@vayucloud.in", capturedFillBody["row"]!["email"]!.ToString());
            Assert.Equal("36ABCDE1234F1Z5", capturedFillBody["row"]!["gstin"]!.ToString());
            Assert.Equal("ABCDE1234F", capturedFillBody["row"]!["pan"]!.ToString());
            Assert.Equal("Hyderabad", capturedFillBody["row"]!["city"]!.ToString());

            // Entity profile also persisted to Hindsight!
            var profiles = await client.ListEntityProfilesAsync();
            Assert.Contains(profiles, p => p.FullName == "Ravi Kumar" && p.Email == "ravi@vayucloud.in");
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task UrlPasteOpensBuiltInWebView2ByDefaultAndChromeOnlyWhenRequested() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_link_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "link-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            string? webViewUrl = null;
            string? chromeUrl = null;
            vm.ChatBrowserOpenRequested += (u, _) => webViewUrl = u;
            vm.ExternalChromeRouteRequested += u => chromeUrl = u;

            var run = new RunItem("links", "fixture", Guid.NewGuid());
            // Default paste -> inbuilt WebView2 (NOT Chrome!)
            string? r1 = await vm.TryExecuteHindsightChatTurnAsync("http://localhost:3010/kyc", run, CancellationToken.None);
            Assert.NotNull(r1);
            Assert.Contains("built-in browser", r1);
            Assert.Equal("http://localhost:3010/kyc", webViewUrl);
            Assert.Null(chromeUrl);
            Assert.True(vm.IsChatBrowserOpen);

            // Explicit Chrome request -> external Chrome fallback!
            string? r2 = await vm.TryExecuteHindsightChatTurnAsync("Open http://localhost:3010/procurement in Chrome", run, CancellationToken.None);
            Assert.NotNull(r2);
            Assert.Contains("external Chrome", r2);
            Assert.Equal("http://localhost:3010/procurement", chromeUrl);

            // Save Link persistence check
            vm.SaveChatLink("http://localhost:3010/kyc", "Local KYC");
            Assert.Contains(vm.SavedLinks, l => l.Label == "Local KYC" && l.Url == "http://localhost:3010/kyc");
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task VoiceModeRoutesBothMemoryDisambiguationAndSpokenNewInfoToExcel() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_voice_route_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "voice-route-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            string xlPath = Path.Combine(tempDir.FullName, "Vendors.xlsx");
            vm.ConnectedExcelPath = xlPath;
            JsonObject? lastRow = null;
            vm.BackendPost = (path, body, _) =>
            {
                if (path == "excel/fill")
                {
                    lastRow = System.Text.Json.JsonSerializer.SerializeToNode(body)?["row"]?.AsObject();
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true, ["row_index"] = 2, ["cells_written"] = 4, ["formulas_preserved"] = 0,
                        ["saved_path"] = xlPath, ["fallback_used"] = false
                    });
                }
                return Task.FromResult<JsonNode>(new JsonObject());
            };

            // Seed 2 Rahuls to confirm Voice Mode speaks clarifying question aloud!
            await client.RetainEntityProfileAsync(new VendorEntityProfile("rahul_v", FullName: "Rahul Sharma", CompanyLegalName: "VayuCloud", City: "Hyderabad", Email: "rs@vayucloud.in"));
            await client.RetainEntityProfileAsync(new VendorEntityProfile("rahul_t", FullName: "Rahul Verma", CompanyLegalName: "TechNova", City: "Bengaluru", Email: "rv@technova.in"));

            var run = new RunItem("voice", "fixture", Guid.NewGuid());
            // Spoken request 1: Fill from memory -> disambiguates cleanly!
            string? ask = await vm.TryExecuteHindsightChatTurnAsync("Fill Rahul's info into my Excel", run, CancellationToken.None);
            Assert.NotNull(ask);
            Assert.Contains("2 matches", ask);
            Assert.True(vm.HasPendingDisambiguation);

            string? resolved = await vm.TryExecuteHindsightChatTurnAsync("VayuCloud", run, CancellationToken.None);
            Assert.NotNull(resolved);
            Assert.Contains("Saved", resolved);
            Assert.Equal("Rahul Sharma", lastRow?["full_name"]?.ToString());

            // Spoken request 2: Speak new info directly -> retains + writes Excel + crisp confirmation!
            string? spokenSave = await vm.TryExecuteHindsightChatTurnAsync(
                "Add Priya Nair, phone 9123456789, email priya@acme.in, city Hyderabad to my Excel",
                run, CancellationToken.None);
            Assert.NotNull(spokenSave);
            Assert.Contains("Priya Nair", spokenSave);
            Assert.Contains("Vendors.xlsx", spokenSave);
            Assert.Equal("Priya Nair", lastRow?["full_name"]?.ToString());
            Assert.Equal("priya@acme.in", lastRow?["email"]?.ToString());
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task RememberAndAddToExcelWritesRowAndNeverTriggersChromeAutopilot() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_rem_xl_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "rem-xl-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            string xlPath = Path.Combine(tempDir.FullName, "Vendors.xlsx");
            vm.ConnectedExcelPath = xlPath;
            JsonObject? capturedRow = null;
            vm.BackendPost = (path, body, _) =>
            {
                if (path == "excel/fill")
                {
                    capturedRow = System.Text.Json.JsonSerializer.SerializeToNode(body)?["row"]?.AsObject();
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true, ["row_index"] = 2, ["cells_written"] = 9, ["formulas_preserved"] = 0,
                        ["saved_path"] = xlPath, ["fallback_used"] = false
                    });
                }
                return Task.FromResult<JsonNode>(new JsonObject());
            };

            var run = new RunItem("rem-xl", "fixture", Guid.NewGuid());
            string? reply = await vm.TryExecuteHindsightChatTurnAsync(
                "Remember and add to excel: Name Rahul Sharma, Company VayuCloud Pvt Ltd, phone 9876543210, email rahul@vayucloud.in, GSTIN 36AABCV4821K1Z5, PAN AABCV4821K, Bank Account 50200048192734, IFSC HDFC0000512, City Hyderabad",
                run, CancellationToken.None);

            Assert.NotNull(reply);
            Assert.DoesNotContain("Chrome", reply, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Rahul Sharma", reply);
            Assert.Contains("Vendors.xlsx", reply);
            Assert.Contains("row 2", reply, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(capturedRow);
            Assert.Equal("Rahul Sharma", capturedRow!["full_name"]?.ToString());
            Assert.Equal("VayuCloud Pvt Ltd", capturedRow["company_legal_name"]?.ToString());
            Assert.Equal("9876543210", capturedRow["phone"]?.ToString());
            Assert.Equal("rahul@vayucloud.in", capturedRow["email"]?.ToString());
            Assert.Equal("36AABCV4821K1Z5", capturedRow["gstin"]?.ToString());
            Assert.Equal("AABCV4821K", capturedRow["pan"]?.ToString());
            Assert.Equal("50200048192734", capturedRow["bank_account_number"]?.ToString());
            Assert.Equal("HDFC0000512", capturedRow["ifsc_code"]?.ToString());
            Assert.Equal("Hyderabad", capturedRow["city"]?.ToString());

            var profiles = await client.ListEntityProfilesAsync();
            Assert.Contains(profiles, p => p.FullName == "Rahul Sharma" && p.CompanyLegalName == "VayuCloud Pvt Ltd");
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task CreateExcelAndAddThreeNumberedVendorsCreatesWorkbookAndWritesAllRows() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_batch_xl_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "batch-xl-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            string expectedPath = Path.Combine(tempDir.FullName, "Vendors_Master.xlsx");
            var capturedRows = new List<JsonObject>();
            vm.BackendPost = (path, body, _) =>
            {
                var node = System.Text.Json.JsonSerializer.SerializeToNode(body)?.AsObject() ?? new JsonObject();
                if (path == "excel/create-blank")
                {
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true, ["path"] = expectedPath,
                        ["headers"] = new JsonArray("Company Legal Name", "Primary Contact", "Email", "Phone", "GSTIN", "PAN", "Address", "City", "Bank Account Number", "IFSC Code")
                    });
                }
                if (path == "excel/fill")
                {
                    if (node["row"] is JsonObject rowObj) capturedRows.Add(rowObj);
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true, ["row_index"] = capturedRows.Count + 1, ["cells_written"] = 8,
                        ["formulas_preserved"] = 0, ["saved_path"] = expectedPath, ["fallback_used"] = false
                    });
                }
                return Task.FromResult<JsonNode>(new JsonObject());
            };

            var run = new RunItem("batch-xl", "fixture", Guid.NewGuid());
            string prompt =
                "Create an excel sheet called Vendors_Master.xlsx and add these 3 vendors: " +
                "1. Name Rahul Sharma, Company VayuCloud Pvt Ltd, phone 9876543210, email rahul@vayucloud.in, GSTIN 36AABCV4821K1Z5, City Hyderabad " +
                "2. Name Rahul Reddy, Company SkyGrid LLP, phone 9876500001, email reddy@skygrid.in, GSTIN 36AABCS1111K1Z2, City Hyderabad " +
                "3. Name Priya Nair, Company Deccan Robotics LLP, phone 9123456789, email priya@deccan.in, GSTIN 29AABCD1234F1Z2, City Bengaluru";

            string? reply = await vm.TryExecuteHindsightChatTurnAsync(prompt, run, CancellationToken.None);

            Assert.NotNull(reply);
            Assert.DoesNotContain("Chrome", reply, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expectedPath, vm.ConnectedExcelPath);
            Assert.Contains("Vendors_Master.xlsx", reply);
            Assert.Equal(3, capturedRows.Count);
            Assert.Equal("Rahul Sharma", capturedRows[0]["full_name"]?.ToString());
            Assert.Equal("Rahul Reddy", capturedRows[1]["full_name"]?.ToString());
            Assert.Equal("Priya Nair", capturedRows[2]["full_name"]?.ToString());
            Assert.Contains("3", reply);

            var profiles = await client.ListEntityProfilesAsync();
            Assert.Equal(3, profiles.Count);
        }
        finally { tempDir.Delete(true); }
    });

    [Fact]
    public Task FillSecondConnectedExcelFromSavedHindsightProfilesWritesAllThreeRows() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("vs_copy_xl_");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            using var client = new HindsightClient(new("", "https://api.hindsight.ai", "copy-xl-test", null), tempDir.FullName);
            vm.AttachHindsightForTest(client);

            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "rahul_sharma_vayucloud", FullName: "Rahul Sharma", CompanyLegalName: "VayuCloud Pvt Ltd",
                City: "Hyderabad", Email: "rahul@vayucloud.in", Phone: "9876543210", Gstin: "36AABCV4821K1Z5"));
            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "rahul_reddy_skygrid", FullName: "Rahul Reddy", CompanyLegalName: "SkyGrid LLP",
                City: "Hyderabad", Email: "reddy@skygrid.in", Phone: "9876500001", Gstin: "36AABCS1111K1Z2"));
            await client.RetainEntityProfileAsync(new VendorEntityProfile(
                "priya_nair_deccan", FullName: "Priya Nair", CompanyLegalName: "Deccan Robotics LLP",
                City: "Bengaluru", Email: "priya@deccan.in", Phone: "9123456789", Gstin: "29AABCD1234F1Z2"));

            string xl2Path = Path.Combine(tempDir.FullName, "Vendors_Copy.xlsx");
            vm.ConnectedExcelPath = xl2Path;
            var capturedRows = new List<JsonObject>();
            vm.BackendPost = (path, body, _) =>
            {
                if (path == "excel/fill")
                {
                    var node = System.Text.Json.JsonSerializer.SerializeToNode(body)?.AsObject();
                    if (node?["row"] is JsonObject rowObj) capturedRows.Add(rowObj);
                    return Task.FromResult<JsonNode>(new JsonObject
                    {
                        ["ok"] = true, ["row_index"] = capturedRows.Count + 1, ["cells_written"] = 7,
                        ["formulas_preserved"] = 0, ["saved_path"] = xl2Path, ["fallback_used"] = false
                    });
                }
                return Task.FromResult<JsonNode>(new JsonObject());
            };

            var run = new RunItem("copy-xl", "fixture", Guid.NewGuid());
            string? reply = await vm.TryExecuteHindsightChatTurnAsync(
                "Fill this connected excel sheet with the same vendor details you saved for Rahul Sharma, Rahul Reddy, and Priya Nair",
                run, CancellationToken.None);

            Assert.NotNull(reply);
            Assert.DoesNotContain("Chrome", reply, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(3, capturedRows.Count);
            Assert.Contains(capturedRows, r => r["full_name"]?.ToString() == "Rahul Sharma");
            Assert.Contains(capturedRows, r => r["full_name"]?.ToString() == "Rahul Reddy");
            Assert.Contains(capturedRows, r => r["full_name"]?.ToString() == "Priya Nair");
            Assert.Contains("Vendors_Copy.xlsx", reply);
            Assert.Contains("3", reply);

            // Also verify "all saved vendors from Hindsight"
            capturedRows.Clear();
            string? replyAll = await vm.TryExecuteHindsightChatTurnAsync(
                "Fill this excel with all saved vendors from Hindsight",
                run, CancellationToken.None);
            Assert.NotNull(replyAll);
            Assert.Equal(3, capturedRows.Count);
        }
        finally { tempDir.Delete(true); }
    });
}
