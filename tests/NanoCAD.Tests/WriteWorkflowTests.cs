using System.Text.Json;
using TextContentBlock = ModelContextProtocol.Protocol.TextContentBlock;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using NanoCAD.McpServer;

internal static class WriteWorkflowTests
{
    private const string Bridge = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Document = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string Other = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string Operation = "dddddddd-dddd-dddd-dddd-dddddddddddd";
    private static readonly ReadContext Current = new(Bridge, Document, "42", "");
    private static readonly Descriptor Local = new(Wire.Version, Bridge, "pipe", 1, 0, 1, "test", "test", "");

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("write workflow keeps exact replay identity with optional units and flags", async () =>
        {
            var implicitUnits = await Bind(new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Bridge,
                ["document_id"] = Document,
                ["expected_revision"] = "42",
                ["operation_id"] = Operation,
                ["validate_only"] = true,
                ["entities"] = new[] { new { type = "Line", start = new[] { 0, 0 }, end = new[] { 5, 0 } } }
            });
            var explicitUnits = await Bind(new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Bridge,
                ["document_id"] = Document,
                ["expected_revision"] = "42",
                ["operation_id"] = Operation,
                ["return_state"] = true,
                ["units"] = "Millimeters",
                ["entities"] = new[] { new { type = "Line", start = new[] { 0, 0 }, end = new[] { 5, 0 } } }
            });
            var parsed = WriteValidation.Parse("create_entities", explicitUnits.Arguments);
            var preview = Wire.Element(new WritePreviewRequest("create_entities", implicitUnits.Arguments));
            Check(implicitUnits.ValidateOnly && !implicitUnits.ReturnState && explicitUnits.ReturnState &&
                  Wire.ValidateBridge(WritePreviewRequest.Route, preview) == Bridge &&
                  WritePreviewRequest.Parse(preview).Fingerprint() == parsed.Fingerprint(), "Preview/observation flags and omitted units must preserve write intent.");
        });
        await test("write workflow resolves only a revision-bound unique active document", async () =>
        {
            var args = new Dictionary<string, object>
            {
                ["expected_revision"] = Current.write_revision!,
                ["operation_id"] = Operation,
                ["entities"] = new[] { new { type = "Point", position = new[] { 1, 2, 0 } } }
            };
            int selections = 0;
            var bound = await WriteRequestOptions.BindAsync("create_entities", Wire.Element(args),
                _ => { selections++; return Local; },
                (chosen, _) => Task.FromResult(new DocumentList(chosen.bridge_instance_id, Document,
                    [new(Document, "active", null, false, false, true, "42")])),
                (_, _, _) => throw new Exception("A current document needs no recovery lookup."), default);
            Check(selections == 1 && ReferenceEquals(bound.SelectedBridge, Local), "A qualified write must retain the single selected bridge.");
            Check(bound.Arguments.GetProperty("document_id").GetString() == Document &&
                  bound.Arguments.GetProperty("bridge_instance_id").GetString() == Bridge &&
                  bound.Arguments.GetProperty("expected_revision").GetString() == "42", "Qualified revision must bind the same drawing.");
            await Reject("STALE_DOCUMENT", () => Bind(args, new(Bridge, Other, [new(Other, "other", null, false, false, true, "42")])));
            await Reject("AMBIGUOUS_DOCUMENT", () => Bind(args, new(Bridge, Document,
                [new(Document, "a", null, false, false, true, "42"), new(Other, "b", null, false, false, false, "42")])));
            await Reject("STALE_DOCUMENT", () => Bind(args, descriptor: Local with { bridge_instance_id = Other }));
            await Reject("AMBIGUOUS_INSTANCE", () => WriteRequestOptions.BindAsync("create_entities", Wire.Element(args),
                _ => throw new DomainException("AMBIGUOUS_INSTANCE", "Choose an instance."), (_, _) => throw new Exception("Do not inspect an ambiguous bridge."),
                (_, _, _) => throw new Exception("Do not query an ambiguous bridge."), default));
            args["expected_revision"] = "42";
            await Reject("INVALID_ARGUMENT", () => Bind(args));
        });
        await test("qualified document replay keeps the bridge, identity checks and cancellation boundary", async () =>
        {
            var args = Wire.Element(new
            {
                expected_revision = Current.write_revision,
                operation_id = Operation,
                entities = new[] { new { type = "Line", start = new[] { 0, 0 }, end = new[] { 2, 0 } } }
            });
            int lookups = 0;
            Task<bool> Reserved(Descriptor chosen, string operationId, CancellationToken _)
            {
                Check(ReferenceEquals(chosen, Local) && operationId == Operation, "Recovery changed the bridge or operation ID.");
                lookups++;
                return Task.FromResult(true);
            }
            Task<WriteRequestOptions> BindTo(Descriptor instance, DocumentList documents, CancellationToken token = default) =>
                WriteRequestOptions.BindAsync("create_entities", args, _ => instance, (_, _) => Task.FromResult(documents), Reserved, token);
            var stale = new DocumentList(Bridge, Document, [new(Document, "active", null, false, false, true, "43")]);
            await Reject("STALE_DOCUMENT", () => BindTo(Local with { bridge_instance_id = Other }, stale));
            await Reject("PROTOCOL_MISMATCH", () => BindTo(Local, stale with { bridge_instance_id = Other }));
            try
            {
                await BindTo(Local, stale, new CancellationToken(true));
                throw new Exception("Cancelled replay was bound.");
            }
            catch (OperationCanceledException) { }
            Check(lookups == 0, "Lookup crossed a lifetime or cancellation boundary.");
            var result = await BindTo(Local, stale);
            Check(lookups == 1 && ReferenceEquals(result.SelectedBridge, Local) &&
                result.Arguments.GetProperty("document_id").GetString() == Document &&
                result.Arguments.GetProperty("expected_revision").GetString() == "42", "The original document or revision changed.");
        });
        await test("scoped replay round trip uses the existing queue for stale, busy or ambiguous documents", async () =>
        {
            using var queue = new WriteQueue(Environment.CurrentManagedThreadId);
            var entities = new[] { new { type = "Line", start = new[] { 0, 0 }, end = new[] { 2, 0 } } };
            var first = new Request(Wire.Version, Guid.NewGuid().ToString("D"), "create_entities", 3000, Wire.Element(new
            {
                bridge_instance_id = Bridge,
                document_id = Document,
                operation_id = Operation,
                expected_revision = "42",
                units = "Millimeters",
                entities
            }));
            var job = queue.Enqueue(first).Job;
            Check(queue.Take() == job && job.TryStart(), "Could not start the simulated write.");
            job.BeginCommit();
            var receipt = Result.Ok(job.OriginalRequestId,
                new CreatedEntities(Operation, "committed", false, [new EntityRef(Bridge, Document, "A")], "single_command"),
                Current with { revision = "43" });
            job.RecordCommit(receipt);
            job.Complete(receipt);
            int writes = 0, lookups = 0;
            string inventory = "STALE_DOCUMENT";
            using var listener = new BridgeListener(Discovery.Describe(Bridge, "scoped-replay-test"), (request, cancel) =>
            {
                if (request.operation == "get_documents")
                {
                    var active = new DocumentInfo(Document, "active", null, false, false, true, "43");
                    return Task.FromResult(inventory switch
                    {
                        "HOST_BUSY" => Result.Fail(request.requestId, new("HOST_BUSY", "Busy.")),
                        "AMBIGUOUS_DOCUMENT" => Result.Ok(request.requestId, new DocumentList(Bridge, Document,
                            [active, new(Other, "other", null, false, false, false, "1")])),
                        _ => Result.Ok(request.requestId, new DocumentList(Bridge, Document, [active]))
                    });
                }
                if (request.operation == "get_operation_result")
                {
                    Interlocked.Increment(ref lookups);
                    return queue.ReadOperationAsync(request, cancel);
                }
                Interlocked.Increment(ref writes);
                if (request.operation != "create_entities" || request.arguments.GetProperty("operation_id").GetString() != Operation)
                    throw new Exception("Unreserved operation reached the write path.");
                return queue.SubmitAsync(request, cancel);
            }, new JsonLog("scoped-replay-test"));
            var service = new ToolService();
            async Task<JsonElement> Call(string id, bool preview = false, int end = 2)
            {
                var args = new Dictionary<string, JsonElement>
                {
                    ["bridge_instance_id"] = Wire.Element(Bridge),
                    ["expected_revision"] = Wire.Element(Current.write_revision!),
                    ["operation_id"] = Wire.Element(id),
                    ["entities"] = Wire.Element(new[] { new { type = "Line", start = new[] { 0, 0 }, end = new[] { end, 0 } } }),
                    ["validate_only"] = Wire.Element(preview)
                };
                var response = await service.CallAsync("create_entities", args, default);
                using var parsed = JsonDocument.Parse(response.Content.OfType<TextContentBlock>().Single().Text);
                return parsed.RootElement.Clone();
            }
            foreach (string failure in new[] { "STALE_DOCUMENT", "AMBIGUOUS_DOCUMENT", "HOST_BUSY" })
            {
                inventory = failure;
                var replay = await Call(Operation);
                Check(replay.GetProperty("data").GetProperty("replayed").GetBoolean() &&
                    replay.GetProperty("context").GetProperty("revision").GetString() == "43", "The original receipt was lost.");
                Check((await Call(Other)).GetProperty("error").GetProperty("code").GetString() == failure, "A fresh request escaped the live guard.");
                Check((await Call(Operation, preview: true)).GetProperty("error").GetProperty("code").GetString() == failure,
                    "A preview used a historical reservation.");
            }
            Check((await Call(Operation, end: 3)).GetProperty("error").GetProperty("code").GetString() == "OPERATION_ID_CONFLICT",
                "Recovery failed to verify the full payload.");
            Check(lookups == 7 && writes == 4 && queue.Count == 0 && queue.LedgerCount == 1,
                "Preview reached the ledger, or recovery scheduled a new operation.");
        });
        await test("write workflow returns verified surviving object geometry and rejects stale observations", async () =>
        {
            var created = new EntityRef(Bridge, Document, "A2");
            var erased = new EntityRef(Bridge, Document, "A1");
            var receipt = Result.Ok(Operation, new ModifiedEntities(Operation, "committed", false, [], [erased], [created], [], "single_command"), Current);
            Task<Result> Read(string tool, object arguments, CancellationToken _)
            {
                var input = Wire.Element(arguments);
                Check(tool == "inspect_objects" && input.GetProperty("handles")[0].GetString() == "A2" &&
                      input.GetProperty("handles").GetArrayLength() == 1 && input.GetProperty("expected_revision").GetString() == "42", "Read only the surviving output at the write revision.");
                return Task.FromResult(Result.Ok(Operation, new
                {
                    items = new[] { new { success = true, entity = new
                { @ref = created, type = "Line", geometry = new { native_curve = new { curve_token = new string('A',64) }, start = new[] { 0,0,0 }, end = new[] { 10,0,0 } } } } }
                }, Current));
            }
            var current = await WriteResultState.ReadAsync("modify_entities", receipt, Read, default);
            Check(current is { status: "observed", observations: not null } && Wire.Element(current.observations).GetRawText().Contains("curve_token"), "Return the fresh editing token.");
            var stale = await WriteResultState.ReadAsync("modify_entities", receipt,
                async (tool, input, token) => (await Read(tool, input, token)) with { context = Current with { revision = "43" } }, default);
            Check(stale is { status: "unavailable", observations: null } && receipt.success, "Stale observation cannot change the write outcome.");
            var pending = Result.Fail(Operation, new("WRITE_OUTCOME_PENDING", "Still running."), Current);
            Check(await WriteResultState.ReadAsync("modify_entities", pending, (_, _, _) => throw new Exception("Pending write read"), default) == null,
                "Pending must not initiate a result read.");
            var earlyReceipt = receipt with { warnings = ["COMMAND_COMPLETION_PENDING: commit is recorded."] };
            Check(await WriteResultState.ReadAsync("modify_entities", earlyReceipt,
                (_, _, _) => throw new Exception("Native command has not ended."), default) is { reason: "COMMAND_COMPLETION_PENDING" },
                "An early commit receipt must wait for command completion before a result read.");
        });
        await test("write workflow returns current block tokens through structural inspection without rereading settings as entities", async () =>
        {
            var block = new EntityRef(Bridge, Document, "A2");
            var changed = new StructureChange(0, "redefine_block_from_dwg", block, "block_definition", "Library", false);
            var receipt = Result.Ok(Operation, new ModifiedStructure(Operation, "committed", false, [changed, changed], "not_guaranteed"), Current);
            int reads = 0;
            Task<Result> Read(string tool, object arguments, CancellationToken _)
            {
                reads++; var input = Wire.Element(arguments);
                Check(tool == "inspect_block" && input.GetProperty("handle").GetString() == "A2" &&
                    input.GetProperty("expected_revision").GetString() == Current.revision, "Use the native block reader at the confirmed write revision.");
                return Task.FromResult(Result.Ok(Operation, new
                {
                    root = block,
                    complete = true,
                    nodes = Array.Empty<object>(),
                    definition_membership = new { definition_token = new string('B', 64) }
                }, Current));
            }
            var observed = await WriteResultState.ReadAsync("modify_structure", receipt, Read, default);
            Check(reads == 1 && observed is { status: "observed", observations: not null } &&
                Wire.Element(observed.observations).GetProperty("blocks")[0].GetProperty("inspection")
                    .GetProperty("definition_membership").GetProperty("definition_token").GetString() == new string('B', 64),
                "Duplicate returned references must yield one fresh native block snapshot and its editing token.");
            var stale = await WriteResultState.ReadAsync("modify_structure", receipt,
                async (tool, input, cancel) => (await Read(tool, input, cancel)) with { context = Current with { revision = "43" } }, default);
            Check(stale is { status: "unavailable", observations: null } && receipt.success, "Do not relabel the committed write when a block observation is stale.");
            var layer = Result.Ok(Operation, new ModifiedStructure(Operation, "committed", false,
                [changed with { kind = "layer" }], "not_guaranteed"), Current);
            Check(await WriteResultState.ReadAsync("modify_structure", layer, (_, _, _) => throw new Exception("Settings must not use an entity reader."), default)
                is { status: "in_result" }, "Keep settings on their existing result route.");
        });
        await test("write workflow transports preview on the read route and observes only committed outputs", async () =>
        {
            var requests = new System.Collections.Concurrent.ConcurrentQueue<Request>();
            var output = new EntityRef(Bridge, Document, "A2");
            using var listener = new BridgeListener(Discovery.Describe(Bridge, "write-workflow-test"), (request, _) =>
            {
                requests.Enqueue(request);
                return Task.FromResult(request.operation switch
                {
                    WritePreviewRequest.Route => Result.Ok(request.requestId,
                        new WritePreviewResult("create_entities", "validated", false, "input_and_available_native_preflight"), Current),
                    "create_entities" => Result.Ok(request.requestId,
                        new { status = "committed", operation_id = Operation, created = new[] { output } }, Current with { revision = "43" }),
                    "inspect_objects" => Result.Ok(request.requestId, new
                    {
                        items = new[] { new
                    {
                        success = true, entity = new { @ref = output, type = "Point", geometry = new { position = new[] { 1, 2, 0 } } }
                    } }
                    }, Current with { revision = "43" }),
                    _ => throw new Exception("Unexpected IPC operation: " + request.operation)
                });
            }, new JsonLog("write-workflow-test"));
            var tool = new ToolService();
            var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Wire.Element(new
            {
                bridge_instance_id = Bridge,
                document_id = Document,
                expected_revision = "42",
                operation_id = Operation,
                entities = new[] { new { type = "Point", position = new[] { 1, 2, 0 } } },
                validate_only = true
            }).GetRawText())!;
            var planned = await tool.CallAsync("create_entities", args, default);
            using (var result = JsonDocument.Parse(planned.Content.OfType<TextContentBlock>().Single().Text))
                Check(!result.RootElement.GetProperty("data").GetProperty("document_changed").GetBoolean(), "Preview claims a document change.");
            Check(requests.TryDequeue(out var previewRequest) && previewRequest.operation == WritePreviewRequest.Route &&
                  WritePreviewRequest.Parse(previewRequest.arguments).OperationId == Operation && requests.IsEmpty,
                "A preview must not enqueue the normal write or issue any follow-up.");
            args.Remove("validate_only");
            args.Add("return_state", Wire.Element(true));
            var written = await tool.CallAsync("create_entities", args, default);
            using (var result = JsonDocument.Parse(written.Content.OfType<TextContentBlock>().Single().Text))
            {
                Check(result.RootElement.GetProperty("data").GetProperty("status").GetString() == "committed" &&
                      result.RootElement.GetProperty("write_state").GetProperty("status").GetString() == "observed", "Write result or current state lost in MCP.");
            }
            Check(requests.TryDequeue(out var write) && write.operation == "create_entities" && !write.arguments.TryGetProperty("return_state", out _) &&
                  requests.TryDequeue(out var inspect) && inspect.operation == "inspect_objects" &&
                  inspect.arguments.GetProperty("expected_revision").GetString() == "43" && requests.IsEmpty, "Observation must use the committed revision.");
        });
        await test("write workflow errors carry a field path and allowed values", async () =>
        {
            var details = InputError.Complete(new("INVALID_ARGUMENT", "$.operations[2].pick_point: Expected point.", false,
                new { path = "$.operations[2].pick_point" })).details;
            Check(Wire.Element(details!).GetProperty("rule").GetString() == "Expected point.", "Preserve parser path and expose its rule.");
            try { await Bind(new Dictionary<string, object> { ["validate_only"] = "yes" }); }
            catch (DomainException failure)
            {
                var error = Wire.Element(failure.Error.details!);
                Check(error.GetProperty("path").GetString() == "$.validate_only" && error.GetProperty("allowed").GetArrayLength() == 2, "Boolean error allowed values.");
                return;
            }
            throw new Exception("Accepted invalid validate_only flag.");
        });
    }

    private static Task<WriteRequestOptions> Bind(Dictionary<string, object> args, DocumentList? documents = null, Descriptor? descriptor = null) =>
        WriteRequestOptions.BindAsync("create_entities", Wire.Element(args), _ => descriptor ?? Local,
            (_, _) => Task.FromResult(documents ?? new DocumentList(Bridge, Document, [new(Document, "only", null, false, false, true, "42")])),
            (_, _, _) => Task.FromResult(false), default);

    private static async Task Reject(string code, Func<Task<WriteRequestOptions>> action)
    {
        try { await action(); }
        catch (DomainException error) when (error.Error.code == code) { return; }
        throw new Exception("Expected " + code);
    }

    private static void Check(bool condition, string detail) { if (!condition) throw new Exception(detail); }
}
