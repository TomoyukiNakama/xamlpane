using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using XamlPane.LanguageService;
using XamlPane.Previewer;

namespace XamlPane.Server;

/// <summary>
/// The LSP front end of <see cref="XamlLanguageService"/>: document synchronisation, completion, hover, definition,
/// diagnostics, code actions, symbols, colours and semantic tokens. Preview messages are in <see cref="PreviewManager"/>.
/// </summary>
internal sealed class LspServer
{
    public const string AddEventHandlerCommand = "xamlpane.addEventHandler";

    private readonly JsonRpc _rpc;
    private readonly Workspace _workspace;
    private readonly PreviewManager _preview;
    private readonly ConcurrentDictionary<string, string> _documents = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _diagnosticTimers = new();
    private bool _shutdown;
    private bool _inlayRefresh;
    private Task _inputChain = Task.CompletedTask;

    public LspServer(Stream input, Stream output)
    {
        _rpc = new JsonRpc(input, output);
        _workspace = new Workspace(Log);
        _preview = new PreviewManager(_rpc, _workspace, uri => _documents.TryGetValue(uri, out var text) ? text : null, Log, OnLayoutFindings);
    }

    private void Log(string message) =>
        _ = _rpc.NotifyAsync("window/logMessage", new JsonObject { ["type"] = 3, ["message"] = message });

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var message = await _rpc.ReadAsync(ct).ConfigureAwait(false);
            if (message == null) break;
            if (_rpc.TryCompleteResponse(message)) continue;
            var method = message["method"]?.GetValue<string>() ?? "";
            if (method == "exit") break;
            var id = message["id"];
            var parameters = message["params"] as JsonObject;
            if (id == null && method.StartsWith("textDocument/did", StringComparison.Ordinal))
            {
                // Document changes in order, before anything that follows them: a completion request sent right
                // after an edit must see that edit. (They only store the text; the work they cause is scheduled.)
                await DispatchAsync(method, null, parameters).ConfigureAwait(false);
                continue;
            }
            if (method == "xamlpane/preview/input")
            {
                // Pointer input in the order it was sent, off the read loop: a click is "down" then "up" in two
                // requests, and on the thread pool the "up" could overtake the "down" (the control then stays pressed).
                _inputChain = _inputChain.ContinueWith(_ => DispatchAsync(method, id, parameters), CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                continue;
            }
            // Everything else on the thread pool: slow requests (project evaluation) must not block typing.
            _ = Task.Run(() => DispatchAsync(method, id, parameters), ct);
        }
        _preview.Dispose();
    }

    private async Task DispatchAsync(string method, JsonNode? id, JsonObject? p)
    {
        try
        {
            var result = await HandleAsync(method, p ?? new JsonObject()).ConfigureAwait(false);
            if (id != null) await _rpc.ReplyAsync(id, result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"{method} failed: {ex}");
            if (id != null) await _rpc.ReplyErrorAsync(id, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task<JsonNode?> HandleAsync(string method, JsonObject p)
    {
        switch (method)
        {
            case "initialize": return Initialize(p);
            case "initialized": return null;
            case "shutdown": _shutdown = true; return null;
            case "textDocument/didOpen":
                SetDocument(p["textDocument"]!["uri"]!.GetValue<string>(), p["textDocument"]!["text"]!.GetValue<string>());
                return null;
            case "textDocument/didChange":
            {
                // Full sync: the last change carries the whole text.
                var changes = p["contentChanges"]!.AsArray();
                if (changes.Count > 0) SetDocument(p["textDocument"]!["uri"]!.GetValue<string>(), changes[changes.Count - 1]!["text"]!.GetValue<string>());
                return null;
            }
            case "textDocument/didClose":
            {
                var uri = p["textDocument"]!["uri"]!.GetValue<string>();
                _documents.TryRemove(uri, out _);
                await _rpc.NotifyAsync("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = new JsonArray() }).ConfigureAwait(false);
                return null;
            }
            case "textDocument/didSave": return null;
            case "workspace/didChangeWatchedFiles":
                _workspace.Invalidate();
                foreach (var uri in _documents.Keys) ScheduleDiagnostics(uri);
                return null;
            case "textDocument/completion": return await CompletionAsync(p).ConfigureAwait(false);
            case "completionItem/resolve": return await ResolveCompletionAsync(p).ConfigureAwait(false);
            case "textDocument/hover": return await HoverAsync(p).ConfigureAwait(false);
            case "textDocument/definition": return await DefinitionAsync(p).ConfigureAwait(false);
            case "textDocument/codeAction": return await CodeActionsAsync(p).ConfigureAwait(false);
            case "textDocument/documentSymbol": return DocumentSymbols(p);
            case "textDocument/documentColor": return await DocumentColorsAsync(p).ConfigureAwait(false);
            case "textDocument/colorPresentation": return ColorPresentation(p);
            case "textDocument/semanticTokens/full": return await SemanticTokensAsync(p).ConfigureAwait(false);
            case "workspace/executeCommand": return await ExecuteCommandAsync(p).ConfigureAwait(false);
            case "textDocument/inlayHint": return await InlayHintsAsync(p).ConfigureAwait(false);
            case "xamlpane/configuration":
                _workspace.Settings.Apply(p);
                foreach (var uri in _documents.Keys) ScheduleDiagnostics(uri);
                if (_inlayRefresh) _ = _rpc.RequestAsync("workspace/inlayHint/refresh", null, TimeSpan.FromSeconds(5));
                return null;
            case "xamlpane/hosts":
            {
                var path = Uris.ToPath(p["uri"]?.GetValue<string>() ?? "");
                if (path == null) return new JsonArray();
                var current = (await _workspace.GetContextAsync(path).ConfigureAwait(false)).HostProject;
                return new JsonArray(_workspace.GetHostCandidates(path).Select(h => (JsonNode)new JsonObject
                {
                    ["path"] = h,
                    ["name"] = Path.GetFileNameWithoutExtension(h),
                    ["current"] = string.Equals(h, current, StringComparison.OrdinalIgnoreCase),
                }).ToArray());
            }
            case "xamlpane/colorScheme": return ColorSchemeColors(p);
            case "xamlpane/toolbox": return await ToolboxAsync(p).ConfigureAwait(false);
            case "xamlpane/insertElement": return await InsertElementAsync(p).ConfigureAwait(false);
            default:
                if (method.StartsWith("xamlpane/preview/", StringComparison.Ordinal)) return await _preview.HandleAsync(method, p).ConfigureAwait(false);
                if (!_shutdown && !method.StartsWith("$/", StringComparison.Ordinal)) Log("Unhandled: " + method);
                return null;
        }
    }

    private JsonNode Initialize(JsonObject p)
    {
        if (p["workspaceFolders"] is JsonArray folders)
        {
            foreach (var folder in folders)
            {
                var path = Uris.ToPath(folder!["uri"]!.GetValue<string>());
                if (path != null) _workspace.Roots.Add(path);
            }
        }
        else if (p["rootUri"]?.GetValue<string>() is string rootUri && Uris.ToPath(rootUri) is string root) _workspace.Roots.Add(root);
        _workspace.Settings.Apply(p["initializationOptions"] as JsonObject);
        _inlayRefresh = p["capabilities"]?["workspace"]?["inlayHint"]?["refreshSupport"]?.GetValue<bool>() ?? false;

        return new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1 },
                ["completionProvider"] = new JsonObject
                {
                    ["resolveProvider"] = true,
                    ["triggerCharacters"] = new JsonArray("<", " ", ".", ":", "{", "\"", "'", "=", "/", "#", "|", "^", ","),
                },
                ["hoverProvider"] = true,
                ["definitionProvider"] = true,
                ["codeActionProvider"] = new JsonObject { ["codeActionKinds"] = new JsonArray("quickfix", "refactor") },
                ["documentSymbolProvider"] = true,
                ["colorProvider"] = true,
                ["inlayHintProvider"] = true,
                ["semanticTokensProvider"] = new JsonObject
                {
                    ["legend"] = new JsonObject { ["tokenTypes"] = new JsonArray(TokenTypes.Select(t => (JsonNode)t).ToArray()), ["tokenModifiers"] = new JsonArray() },
                    ["full"] = true,
                },
                ["executeCommandProvider"] = new JsonObject { ["commands"] = new JsonArray(AddEventHandlerCommand) },
            },
            ["serverInfo"] = new JsonObject { ["name"] = "xamlpane", ["version"] = typeof(LspServer).Assembly.GetName().Version?.ToString() },
        };
    }

    // ------------------------------------------------------------------ documents

    private void SetDocument(string uri, string text)
    {
        _documents[uri] = text;
        ScheduleDiagnostics(uri);
        _preview.OnDocumentChanged(uri);
    }

    private (string Uri, string Text, int Offset)? Position(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        if (!_documents.TryGetValue(uri, out var text)) return null;
        return (uri, text, Positions.OffsetAt(text, p["position"]!));
    }

    private async Task<(XamlLanguageService Service, DocumentationProvider? Docs)> ServiceAsync(string uri)
    {
        var path = Uris.ToPath(uri);
        if (path == null) return (Workspace.EmptyService, null);
        var context = await _workspace.GetContextAsync(path).ConfigureAwait(false);
        return _workspace.GetService(context);
    }

    // ------------------------------------------------------------------ completion

    private async Task<JsonNode?> CompletionAsync(JsonObject p)
    {
        if (Position(p) is not var (uri, text, offset)) return null;
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var result = service.GetCompletions(text, offset);
        if (result == null) return new JsonObject { ["isIncomplete"] = false, ["items"] = new JsonArray() };

        var range = Positions.Range(text, result.ReplaceStart, result.ReplaceLength);
        var items = new JsonArray();
        foreach (var item in result.Items)
        {
            var lsp = new JsonObject
            {
                ["label"] = item.DisplayText,
                ["kind"] = CompletionKindOf(item.Kind),
                ["sortText"] = (item.Priority <= 0 ? "0" : item.Priority >= 7 ? "9" : "5") + item.DisplayText,
                ["filterText"] = item.DisplayText.TrimStart('<', '{', ':'),
            };
            if (item.Detail != null) lsp["detail"] = item.Detail;
            if (item.CaretBackOffset > 0)
            {
                // A snippet only to say where the caret goes ($0).
                var caret = item.InsertText.Length - item.CaretBackOffset;
                lsp["insertTextFormat"] = 2;
                lsp["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = EscapeSnippet(item.InsertText.Substring(0, caret)) + "$0" + EscapeSnippet(item.InsertText.Substring(caret)) };
            }
            else
            {
                lsp["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = item.InsertText };
            }
            if (item.AdditionalEdits.Count > 0)
                lsp["additionalTextEdits"] = new JsonArray(item.AdditionalEdits.Select(e => (JsonNode)Positions.TextEdit(text, e)).ToArray());
            if (item.NewHandler != null)
            {
                lsp["command"] = new JsonObject
                {
                    ["title"] = "Create event handler",
                    ["command"] = AddEventHandlerCommand,
                    ["arguments"] = new JsonArray(uri, item.NewHandler.ClassName, item.NewHandler.MethodName, item.NewHandler.ArgsTypeName),
                };
            }
            else if (item.Retrigger)
            {
                lsp["command"] = new JsonObject { ["title"] = "Suggest", ["command"] = "editor.action.triggerSuggest" };
            }
            lsp["data"] = new JsonObject { ["uri"] = uri, ["doc"] = item.DocumentationId, ["description"] = item.Description };
            items.Add(lsp);
        }
        return new JsonObject { ["isIncomplete"] = false, ["items"] = items };
    }

    private static string EscapeSnippet(string text) => text.Replace("\\", "\\\\").Replace("$", "\\$").Replace("}", "\\}");

    private async Task<JsonNode?> ResolveCompletionAsync(JsonObject item)
    {
        if (item["data"] is not JsonObject data) return item.DeepClone();
        var (_, docs) = await ServiceAsync(data["uri"]?.GetValue<string>() ?? "").ConfigureAwait(false);
        var summary = docs?.GetSummary(data["doc"]?.GetValue<string>());
        var description = data["description"]?.GetValue<string>();
        var markdown = (description == null ? "" : "```\n" + description + "\n```\n") + (summary ?? "");
        var resolved = (JsonObject)item.DeepClone();
        if (markdown.Length > 0) resolved["documentation"] = new JsonObject { ["kind"] = "markdown", ["value"] = markdown };
        return resolved;
    }

    private static int CompletionKindOf(CompletionKind kind) => kind switch
    {
        CompletionKind.Class => 7,
        CompletionKind.Property => 10,
        CompletionKind.AttachedProperty => 10,
        CompletionKind.Event => 23,
        CompletionKind.EnumValue => 20,
        CompletionKind.Namespace => 9,
        CompletionKind.MarkupExtension => 3,
        CompletionKind.Resource => 21,
        CompletionKind.Method => 2,
        CompletionKind.Color => 16,
        CompletionKind.Name => 6,
        CompletionKind.Snippet => 15,
        _ => 14,
    };

    // ------------------------------------------------------------------ hover, definition

    private async Task<JsonNode?> HoverAsync(JsonObject p)
    {
        if (Position(p) is not var (uri, text, offset)) return null;
        var (service, docs) = await ServiceAsync(uri).ConfigureAwait(false);
        var info = service.GetQuickInfo(text, offset);
        var picture = ValuePicture(service, uri, text, offset, out var pictureStart, out var pictureLength);
        if (info == null && picture == null) return null;

        var markdown = "";
        if (info != null)
        {
            var summary = docs?.GetSummary(info.DocumentationId);
            markdown = "```\n" + info.Signature + "\n```" + (summary == null ? "" : "\n\n" + summary)
                       + (info.Notes.Count == 0 ? "" : "\n\n" + string.Join("  \n", info.Notes.Select(n => "*" + n + "*")));
        }
        if (picture != null) markdown += (markdown.Length == 0 ? "" : "\n\n---\n\n") + picture;
        return new JsonObject
        {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = markdown },
            ["range"] = info != null ? Positions.Range(text, info.Start, info.Length) : Positions.Range(text, pictureStart, pictureLength),
        };
    }

    /// <summary>
    /// Markdown with a picture of the value at a position: the Grid cell of Grid.Row/Column, the four sides of a
    /// Thickness or CornerRadius, path data drawn as a shape, the image an image source refers to.
    /// </summary>
    private static string? ValuePicture(XamlLanguageService service, string uri, string text, int offset, out int start, out int length)
    {
        start = length = 0;
        try
        {
            var visual = service.GetValueVisual(text, offset, out start, out length, out var title);
            if (visual == null) return null;
            var caption = title.Length == 0 ? "" : title + "  \n";
            if (visual is ThicknessVisual thickness) caption = thickness.Describe() + "  \n";
            if (visual is ImageVisual image)
            {
                var path = Uris.ToPath(uri);
                var file = path == null ? null : ImageSourceResolver.Resolve(image.Source, path);
                if (file == null || !File.Exists(file)) return null;
                return $"{Path.GetFileName(file)}  \n![{Path.GetFileName(file)}]({Uris.FromPath(file)}|width=160)";
            }
            var data = ValueVisualSvg.RenderDataUri(visual);
            return data == null ? null : caption + "![](" + data + ")";
        }
        catch (Exception)
        {
            return null; // a picture is a nicety: never fail the hover for it
        }
    }

    private async Task<JsonNode?> DefinitionAsync(JsonObject p)
    {
        if (Position(p) is not var (uri, text, offset)) return null;
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var target = service.GetDefinition(text, offset);
        if (target == null) return null;
        if (target.Kind == DefinitionKind.Document)
            return new JsonObject { ["uri"] = uri, ["range"] = Positions.Range(text, target.DocumentOffset, 0) };
        if (target.TypeName == null || (target.AssemblyName?.StartsWith("Avalonia", StringComparison.Ordinal) ?? false)) return null;

        var location = SourceLocator.Find(_workspace.SourceDirectories, target.TypeName, target.Kind == DefinitionKind.Member ? target.MemberName : null);
        if (location == null) return null;
        var position = new JsonObject { ["line"] = location.Line - 1, ["character"] = location.Column - 1 };
        return new JsonObject
        {
            ["uri"] = Uris.FromPath(location.FilePath),
            ["range"] = new JsonObject { ["start"] = position, ["end"] = position.DeepClone() },
        };
    }

    // ------------------------------------------------------------------ diagnostics, code actions

    /// <summary>What the layout checks of the Variants view found, with the text they were made for.</summary>
    private readonly ConcurrentDictionary<string, (string Text, IReadOnlyList<LayoutFinding> Findings)> _layout = new();

    private void OnLayoutFindings(string uri, string text, IReadOnlyList<LayoutFinding> findings)
    {
        if (findings.Count > 0) _layout[uri] = (text, findings);
        else if (!_layout.TryRemove(uri, out _)) return;
        ScheduleDiagnostics(uri);
    }

    /// <summary>The layout findings as diagnostics of the current text: the name of the element is underlined.</summary>
    private IEnumerable<XamlDiagnostic> LayoutDiagnostics(string uri, string text)
    {
        if (!_layout.TryGetValue(uri, out var layout)) yield break;
        var document = XamlDocument.Parse(text);
        foreach (var finding in layout.Findings)
        {
            if (LayoutChecks.Follow(layout.Text, text, finding.Offset) is not int offset) continue;
            var node = document.FindElementStartingAt(offset);
            if (node == null || node.Element.NameEnd <= offset + 1) continue;
            yield return new XamlDiagnostic
            {
                Start = offset + 1, Length = node.Element.NameEnd - offset - 1, Code = finding.Code, Message = finding.Message,
                Severity = finding.IsWarning ? DiagnosticSeverity.Warning : DiagnosticSeverity.Information,
            };
        }
    }

    private void ScheduleDiagnostics(string uri)
    {
        var cts = new CancellationTokenSource();
        _diagnosticTimers.AddOrUpdate(uri, cts, (_, previous) =>
        {
            previous.Cancel();
            return cts;
        });
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cts.Token).ConfigureAwait(false);
                if (!_documents.TryGetValue(uri, out var text)) return;
                var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
                var diagnostics = _workspace.Settings.Diagnostics ? service.GetDiagnostics(text) : new List<XamlDiagnostic>();
                if (cts.IsCancellationRequested) return;
                if (_workspace.Settings.Diagnostics) diagnostics.AddRange(LayoutDiagnostics(uri, text));
                var array = new JsonArray();
                foreach (var d in diagnostics)
                {
                    array.Add(new JsonObject
                    {
                        ["range"] = Positions.Range(text, d.Start, d.Length),
                        ["severity"] = d.Severity == DiagnosticSeverity.Error ? 1 : d.Severity == DiagnosticSeverity.Warning ? 2 : 3,
                        ["code"] = d.Code,
                        ["source"] = "xamlpane",
                        ["message"] = d.Message,
                    });
                }
                await _rpc.NotifyAsync("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = array }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Diagnostics failed: " + ex.Message);
            }
        });
    }

    private async Task<JsonNode?> CodeActionsAsync(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        if (!_documents.TryGetValue(uri, out var text)) return null;
        var start = Positions.OffsetAt(text, p["range"]!["start"]!);
        var end = Positions.OffsetAt(text, p["range"]!["end"]!);
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var result = new JsonArray();
        foreach (var action in service.GetCodeActions(text, start, Math.Max(0, end - start)))
        {
            result.Add(new JsonObject
            {
                ["title"] = action.Title,
                ["kind"] = action.IsRefactoring ? "refactor" : "quickfix",
                ["edit"] = new JsonObject
                {
                    ["changes"] = new JsonObject { [uri] = new JsonArray(action.Edits.Select(e => (JsonNode)Positions.TextEdit(text, e)).ToArray()) },
                },
            });
        }
        return result;
    }

    // ------------------------------------------------------------------ symbols, colours, tokens

    private JsonNode? DocumentSymbols(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        if (!_documents.TryGetValue(uri, out var text)) return null;
        var root = XamlLanguageService.GetOutline(text);
        return root == null ? new JsonArray() : new JsonArray(Symbol(text, root));
    }

    private static JsonObject Symbol(string text, OutlineNode node) => new()
    {
        ["name"] = node.Name,
        ["detail"] = node.Detail,
        ["kind"] = node.IsPropertyElement ? 7 : 5, // Property / Class
        ["range"] = Positions.Range(text, node.Start, Math.Max(0, node.End - node.Start)),
        ["selectionRange"] = Positions.Range(text, node.NameStart, node.Name.Length),
        ["children"] = new JsonArray(node.Children.Select(c => (JsonNode)Symbol(text, c)).ToArray()),
    };

    private async Task<JsonNode?> DocumentColorsAsync(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        if (!_documents.TryGetValue(uri, out var text)) return null;
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var result = new JsonArray();
        foreach (var c in service.GetColors(text))
        {
            result.Add(new JsonObject
            {
                ["range"] = Positions.Range(text, c.Start, c.Length),
                ["color"] = new JsonObject { ["red"] = c.R / 255.0, ["green"] = c.G / 255.0, ["blue"] = c.B / 255.0, ["alpha"] = c.A / 255.0 },
            });
        }
        return result;
    }

    private static JsonNode ColorPresentation(JsonObject p)
    {
        int Channel(string name) => (int)Math.Round(p["color"]![name]!.GetValue<double>() * 255);
        var alpha = Channel("alpha");
        var label = alpha == 255 ? $"#{Channel("red"):X2}{Channel("green"):X2}{Channel("blue"):X2}" : $"#{alpha:X2}{Channel("red"):X2}{Channel("green"):X2}{Channel("blue"):X2}";
        return new JsonArray(new JsonObject { ["label"] = label });
    }

    /// <summary>
    /// "S" after the name of each element that styles of the document apply to: the tooltip lists the styles and
    /// their setters, Ctrl+Click goes to the first one.
    /// </summary>
    private async Task<JsonNode?> InlayHintsAsync(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        var result = new JsonArray();
        if (!_workspace.Settings.StyleIndicators || !_documents.TryGetValue(uri, out var text)) return result;
        var start = p["range"] == null ? 0 : Positions.OffsetAt(text, p["range"]!["start"]!);
        var end = p["range"] == null ? text.Length : Positions.OffsetAt(text, p["range"]!["end"]!);
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        foreach (var element in service.GetStyleMatches(text))
        {
            if (element.NameEnd < start || element.NameEnd > end || element.Styles.Count == 0) continue;
            var tooltip = string.Join("\n\n", element.Styles.Select(s =>
                "**" + s.Selector.Replace("*", "\\*") + "**" + (s.Setters.Count == 0 ? "" : "  \n" + string.Join("  \n", s.Setters.Select(x => "`" + x + "`")))));
            var part = new JsonObject
            {
                ["value"] = element.Styles.Count == 1 ? "S" : "S" + element.Styles.Count,
                ["tooltip"] = new JsonObject { ["kind"] = "markdown", ["value"] = tooltip },
            };
            // Ctrl+Click goes to the first style: through the client's own command when it has one (VS Code does not
            // move the caret for a link "location" inside the same document), otherwise as a plain location.
            var target = Positions.Position(text, element.Styles[0].StyleStart);
            if (_workspace.Settings.RevealCommand is string reveal)
            {
                part["command"] = new JsonObject
                {
                    ["title"] = "Go to the style",
                    ["command"] = reveal,
                    ["arguments"] = new JsonArray(uri, target["line"]!.GetValue<int>(), target["character"]!.GetValue<int>()),
                };
            }
            else
            {
                part["location"] = new JsonObject { ["uri"] = uri, ["range"] = new JsonObject { ["start"] = target, ["end"] = target.DeepClone() } };
            }
            result.Add(new JsonObject
            {
                ["position"] = Positions.Position(text, element.NameEnd),
                ["label"] = new JsonArray(part),
                ["paddingLeft"] = true,
            });
        }
        return result;
    }

    // One semantic token type per kind. A client that says it knows our own types (initializationOptions
    // xamlTokenTypes: the VS Code extension, which maps them to theme scopes and to the colour schemes) gets those;
    // any other client gets the nearest standard type.
    private static readonly (XamlTokenKind Kind, string Own, string Standard)[] TokenKinds =
    {
        (XamlTokenKind.Operator, "xamlDelimiter", "operator"),
        (XamlTokenKind.ExtensionName, "xamlExtension", "class"),
        (XamlTokenKind.ParameterName, "xamlParameter", "parameter"),
        (XamlTokenKind.ParameterValue, "xamlParameterValue", "property"),
        (XamlTokenKind.Brace, "xamlDelimiter", "operator"),
        (XamlTokenKind.Delimiter, "xamlDelimiter", "operator"),
        (XamlTokenKind.ElementName, "xamlElement", "class"),
        (XamlTokenKind.Prefix, "xamlPrefix", "namespace"),
        (XamlTokenKind.PropertyName, "xamlProperty", "property"),
        (XamlTokenKind.AttachedPropertyName, "xamlAttachedProperty", "property"),
        (XamlTokenKind.EventName, "xamlEvent", "event"),
        (XamlTokenKind.Directive, "xamlDirective", "keyword"),
        (XamlTokenKind.Value, "xamlValue", "string"),
        (XamlTokenKind.Comment, "xamlComment", "comment"),
    };

    private string[] TokenTypes => TokenKinds.Select(k => _workspace.Settings.OwnTokenTypes ? k.Own : k.Standard).Distinct().ToArray();

    /// <summary>The colours of a scheme: {"xamlElement": "#RRGGBB", ...}; empty for "editor".</summary>
    private static JsonNode ColorSchemeColors(JsonObject p)
    {
        var colors = XamlColorSchemes.Get(XamlColorSchemes.Parse(p["scheme"]?.GetValue<string>()), p["dark"]?.GetValue<bool>() ?? true);
        var result = new JsonObject();
        foreach (var (kind, own, _) in TokenKinds)
        {
            if (colors.TryGetValue(kind, out var color)) result[own] = color;
        }
        return result;
    }

    private async Task<JsonNode?> SemanticTokensAsync(JsonObject p)
    {
        var uri = p["textDocument"]!["uri"]!.GetValue<string>();
        if (!_documents.TryGetValue(uri, out var text)) return null;
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var types = TokenTypes;
        var typeOf = TokenKinds.ToDictionary(k => k.Kind, k => Array.IndexOf(types, _workspace.Settings.OwnTokenTypes ? k.Own : k.Standard));
        var data = new JsonArray();
        int previousLine = 0, previousCharacter = 0;
        void Emit(int line, int character, int length, int type)
        {
            if (length <= 0) return;
            data.Add(line - previousLine);
            data.Add(line == previousLine ? character - previousCharacter : character);
            data.Add(length);
            data.Add(type);
            data.Add(0);
            previousLine = line;
            previousCharacter = character;
        }

        foreach (var token in service.GetTokens(text).OrderBy(t => t.Start))
        {
            if (!typeOf.TryGetValue(token.Kind, out var type) || type < 0) continue;
            // A token must stay on one line: values and comments that span lines are sent line by line.
            var start = token.Start;
            var end = Math.Min(text.Length, token.Start + token.Length);
            while (start < end)
            {
                var newline = text.IndexOf('\n', start, end - start);
                var lineEnd = newline < 0 ? end : newline;
                var length = lineEnd - start;
                if (length > 0 && text[lineEnd - 1] == '\r') length--;
                var (line, character) = Positions.At(text, start);
                Emit(line, character, length, type);
                start = newline < 0 ? end : newline + 1;
            }
        }
        return new JsonObject { ["data"] = data };
    }

    // ------------------------------------------------------------------ commands, toolbox

    private async Task<JsonNode?> ExecuteCommandAsync(JsonObject p)
    {
        if (p["command"]?.GetValue<string>() != AddEventHandlerCommand || p["arguments"] is not JsonArray args || args.Count < 4) return null;
        var xamlPath = Uris.ToPath(args[0]!.GetValue<string>());
        if (xamlPath == null) return null;
        var handler = new NewEventHandler { ClassName = args[1]!.GetValue<string>(), MethodName = args[2]!.GetValue<string>(), ArgsTypeName = args[3]!.GetValue<string>() };
        var codeBehind = xamlPath + ".cs";
        var codeUri = Uris.FromPath(codeBehind);
        if (!_documents.TryGetValue(codeUri, out var source))
        {
            if (!File.Exists(codeBehind))
            {
                Log($"{Path.GetFileName(codeBehind)} not found: add {handler.MethodName} to {handler.ClassName} yourself.");
                return null;
            }
            source = await File.ReadAllTextAsync(codeBehind).ConfigureAwait(false);
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(source, @"\b" + System.Text.RegularExpressions.Regex.Escape(handler.MethodName) + @"\s*\(")) return null;
        var edit = CodeBehindEditor.CreateHandler(source, handler, out _);
        if (edit == null)
        {
            Log($"Class {handler.ClassName} not found in {Path.GetFileName(codeBehind)}.");
            return null;
        }
        await _rpc.RequestAsync("workspace/applyEdit", new JsonObject
        {
            ["label"] = "Add " + handler.MethodName,
            ["edit"] = new JsonObject { ["changes"] = new JsonObject { [codeUri] = new JsonArray(Positions.TextEdit(source, edit)) } },
        }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return null;
    }

    private async Task<JsonNode?> ToolboxAsync(JsonObject p)
    {
        var (service, _) = await ServiceAsync(p["uri"]!.GetValue<string>()).ConfigureAwait(false);
        return new JsonArray(service.GetToolboxItems().Select(i => (JsonNode)new JsonObject { ["name"] = i.Name, ["fullName"] = i.FullName, ["category"] = i.Category }).ToArray());
    }

    private async Task<JsonNode?> InsertElementAsync(JsonObject p)
    {
        if (Position(p) is not var (uri, text, offset)) return null;
        var (service, _) = await ServiceAsync(uri).ConfigureAwait(false);
        var action = service.CreateElementInsertion(text, offset, p["type"]!.GetValue<string>(), out _);
        if (action == null) return null;
        return new JsonObject { ["changes"] = new JsonObject { [uri] = new JsonArray(action.Edits.Select(e => (JsonNode)Positions.TextEdit(text, e)).ToArray()) } };
    }
}

/// <summary>LSP positions (zero-based line / UTF-16 character) ↔ string offsets.</summary>
internal static class Positions
{
    public static int OffsetAt(string text, JsonNode position)
    {
        var line = position["line"]!.GetValue<int>();
        var character = position["character"]!.GetValue<int>();
        var offset = 0;
        for (var l = 0; l < line; l++)
        {
            var newline = text.IndexOf('\n', offset);
            if (newline < 0) return text.Length;
            offset = newline + 1;
        }
        var end = text.IndexOf('\n', offset);
        if (end < 0) end = text.Length;
        return Math.Min(offset + character, end);
    }

    public static (int Line, int Character) At(string text, int offset)
    {
        offset = Math.Max(0, Math.Min(offset, text.Length));
        var line = 0;
        var lineStart = 0;
        for (var i = 0; i < offset; i++)
        {
            if (text[i] != '\n') continue;
            line++;
            lineStart = i + 1;
        }
        return (line, offset - lineStart);
    }

    public static JsonObject Position(string text, int offset)
    {
        var (line, character) = At(text, offset);
        return new JsonObject { ["line"] = line, ["character"] = character };
    }

    public static JsonObject Range(string text, int start, int length) =>
        new() { ["start"] = Position(text, start), ["end"] = Position(text, start + length) };

    public static JsonObject TextEdit(string text, TextEdit edit) =>
        new() { ["range"] = Range(text, edit.Offset, edit.Length), ["newText"] = edit.Text };
}

internal static class Uris
{
    public static string? ToPath(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile) return null;
        var path = parsed.LocalPath;
        // "/c:/dir" on Windows
        if (path.Length > 2 && path[0] == '/' && path[2] == ':') path = path.Substring(1);
        return Path.GetFullPath(path);
    }

    /// <summary>The form VS Code uses: lower-case drive letter, encoded colon.</summary>
    public static string FromPath(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (full.Length > 1 && full[1] == ':') full = "/" + char.ToLowerInvariant(full[0]) + "%3A" + full.Substring(2);
        return "file://" + string.Join("/", full.Split('/').Select(s => s.Contains("%3A") ? s : Uri.EscapeDataString(s)));
    }
}
