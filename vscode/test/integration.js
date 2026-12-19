// Integration test run inside a real VS Code (Extension Development Host) against samples/SampleApp:
//   code --extensionDevelopmentPath=vscode --extensionTestsPath=vscode/test/integration.js samples/SampleApp
// Results go to the file named by XAMLPANE_TEST_OUT (JSON lines). With XAMLPANE_TEST_HOLD=<file> the window
// stays open, with the preview shown, until that file exists (for manual / screenshot checks of the preview);
// meanwhile a file <hold>.xaml replaces the (unsaved) document text and <hold>.cmd.json runs a command or changes a setting.
const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

const out = process.env.XAMLPANE_TEST_OUT;
const results = [];
function record(name, ok, detail) {
    results.push({ name, ok, detail });
    if (out) fs.appendFileSync(out, JSON.stringify({ name, ok, detail }) + '\n');
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function until(what, probe, seconds = 30) {
    const deadline = Date.now() + seconds * 1000;
    for (;;) {
        const value = await probe();
        if (value) return value;
        if (Date.now() > deadline) throw new Error('Timed out waiting for ' + what);
        await sleep(300);
    }
}
/** Position just after the first occurrence of `before` followed by `after`. */
function find(document, before, after = '') {
    const index = document.getText().indexOf(before + after);
    if (index < 0) throw new Error('Not in document: ' + before + after);
    return document.positionAt(index + before.length);
}
async function step(name, action) {
    try {
        record(name, true, await action());
    } catch (e) {
        record(name, false, String(e && e.stack || e));
    }
}
async function revertAll() {
    for (const document of vscode.workspace.textDocuments.filter(d => d.isDirty)) {
        await vscode.window.showTextDocument(document, vscode.ViewColumn.One);
        await vscode.commands.executeCommand('workbench.action.files.revert');
    }
}

exports.run = async function () {
    const root = vscode.workspace.workspaceFolders[0].uri.fsPath;
    // XAMLPANE_TEST_PREVIEW=<file relative to the folder>: no steps, only that file's preview held open
    // (for looking at other workspaces; the commands of the hold phase work).
    const only = process.env.XAMLPANE_TEST_PREVIEW;
    if (only) {
        await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(path.join(root, only)), vscode.ViewColumn.One);
        await vscode.commands.executeCommand('xamlpane.showPreview');
        const flag = process.env.XAMLPANE_TEST_HOLD;
        while (flag && !fs.existsSync(flag)) {
            if (fs.existsSync(flag + '.cmd.json')) {
                const request = JSON.parse(fs.readFileSync(flag + '.cmd.json', 'utf8'));
                fs.unlinkSync(flag + '.cmd.json');
                await vscode.commands.executeCommand(request.command, ...(request.args || []));
            }
            await sleep(500);
        }
        return;
    }
    const file = path.join(root, 'Views', 'DemoView.axaml');
    const document = await vscode.workspace.openTextDocument(file);
    // Editors are replaced when navigating away and back: always ask for the current one.
    const ed = () => vscode.window.showTextDocument(document, vscode.ViewColumn.One);
    let editor = await ed();
    const original = document.getText();
    const uri = document.uri;

    await step('language id', async () => {
        if (document.languageId !== 'axaml') throw new Error(document.languageId);
        return document.languageId;
    });

    await step('hover (server ready)', async () => {
        const position = find(document, '{Binding Person.Na', 'me}');
        const hovers = await until('hover', async () => {
            const h = await vscode.commands.executeCommand('vscode.executeHoverProvider', uri, position);
            return h && h.length ? h : null;
        }, 60);
        const text = hovers.map(h => h.contents.map(c => c.value || c).join('\n')).join('\n');
        if (!text.includes('PersonViewModel.Name')) throw new Error(text);
        return text.split('\n').filter(l => l.trim() && !l.startsWith('```'))[0];
    });

    await step('go to definition', async () => {
        const locations = await vscode.commands.executeCommand('vscode.executeDefinitionProvider', uri, find(document, '{Binding Person.Na', 'me}'));
        if (!locations || !locations.length) throw new Error('no definition');
        const target = locations[0].uri || locations[0].targetUri;
        const range = locations[0].range || locations[0].targetRange;
        if (!target.fsPath.endsWith('MainViewModel.cs')) throw new Error(target.fsPath);
        // Really navigate, as F12 does.
        editor = await ed();
        editor.selection = new vscode.Selection(find(document, '{Binding Person.Na', 'me}'), find(document, '{Binding Person.Na', 'me}'));
        await vscode.commands.executeCommand('editor.action.revealDefinition');
        const active = await until('navigation', () => {
            const e = vscode.window.activeTextEditor;
            return e && e.document.fileName.endsWith('MainViewModel.cs') ? e : null;
        }, 10);
        const line = active.document.lineAt(active.selection.active.line).text.trim();
        await vscode.window.showTextDocument(document, vscode.ViewColumn.One);
        if (!line.includes('Name')) throw new Error('caret on: ' + line);
        return `${path.basename(target.fsPath)}:${range.start.line + 1} -> "${line}"`;
    });

    await step('definition inside the document (StaticResource)', async () => {
        const locations = await vscode.commands.executeCommand('vscode.executeDefinitionProvider', uri, find(document, '{StaticResource Accent', 'Brush}'));
        if (!locations || !locations.length) throw new Error('no definition');
        const range = locations[0].range || locations[0].targetRange;
        const line = document.lineAt(range.start.line).text.trim();
        if (!line.includes('x:Key="AccentBrush"')) throw new Error(line);
        return `line ${range.start.line + 1}: ${line}`;
    });

    await step('diagnostic + quick fix applied', async () => {
        editor = await ed();
        const at = find(document, 'Text="{Binding Title}"');
        await editor.edit(b => b.insert(at, ' Foregroud="Red"'));
        const diagnostics = await until('diagnostics', () => {
            const d = vscode.languages.getDiagnostics(uri).filter(x => x.code === 'XP002');
            return d.length ? d : null;
        });
        const actions = await vscode.commands.executeCommand('vscode.executeCodeActionProvider', uri, diagnostics[0].range);
        const fix = (actions || []).find(a => a.title === "Change to 'Foreground'");
        if (!fix) throw new Error('actions: ' + (actions || []).map(a => a.title).join(', '));
        if (!await vscode.workspace.applyEdit(fix.edit)) throw new Error('edit not applied');
        if (!document.getText().includes('Text="{Binding Title}" Foreground="Red"')) throw new Error('text not fixed');
        await until('diagnostics cleared', () => vscode.languages.getDiagnostics(uri).length === 0);
        return `"${diagnostics[0].message}" -> ${fix.title}; all actions: ${actions.map(a => a.title).join(' | ')}`;
    });
    await revertAll();

    await step('refactoring applied (extract shared properties into a style)', async () => {
        editor = await ed();
        const at = find(document, '', '<Button x:Name="OkButton"');
        await editor.edit(b => b.insert(at, '<Border Margin="4" Padding="2" />\n      <Border Margin="4" Padding="2" />\n      '));
        const position = find(document, '<Bor', 'der Margin="4"');
        const actions = await vscode.commands.executeCommand('vscode.executeCodeActionProvider', uri, new vscode.Range(position, position));
        const extract = (actions || []).find(a => a.title.startsWith('Extract '));
        if (!extract) throw new Error('actions: ' + (actions || []).map(a => a.title).join(', '));
        if (!await vscode.workspace.applyEdit(extract.edit)) throw new Error('edit not applied');
        const style = document.getText().split('\n').find(l => l.includes('<Style Selector="Border'));
        if (!style) throw new Error('no style added');
        return `${extract.title} [${extract.kind && extract.kind.value}] -> ${style.trim()}`;
    });
    await revertAll();

    await step('new event handler through the suggestion list', async () => {
        editor = await ed();
        const at = find(document, '', '<Button x:Name="OkButton"');
        await editor.edit(b => b.insert(at, '<Button x:Name="Save" Click="" />\n      '));
        const caret = find(document, '<Button x:Name="Save" Click="');
        editor.selection = new vscode.Selection(caret, caret);
        // The list appears asynchronously (and only in a focused window): try a few times.
        for (let attempt = 0; attempt < 4 && !document.getText().includes('Click="Save_Click"'); attempt++) {
            await vscode.commands.executeCommand('editor.action.triggerSuggest');
            await sleep(2500);
            await vscode.commands.executeCommand('acceptSelectedSuggestion');
            await sleep(500);
        }
        try {
            await until('attribute value', () => document.getText().includes('Click="Save_Click"'), 10);
        } catch (e) {
            const list = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider', uri, caret);
            const labels = list.items.slice(0, 5).map(i => `${i.label.label || i.label} (sort ${i.sortText}, preselect ${i.preselect})`);
            throw new Error(`line after accept: ${document.lineAt(caret.line).text.trim()}; items: ${labels.join(' | ')}`);
        }
        const codeBehind = await until('code-behind edit', () => {
            const d = vscode.workspace.textDocuments.find(x => x.fileName.endsWith('DemoView.axaml.cs'));
            return d && d.getText().includes('Save_Click') ? d : null;
        }, 15);
        const line = codeBehind.getText().split('\n').find(l => l.includes('Save_Click')).trim();
        return `${path.basename(codeBehind.fileName)} (dirty=${codeBehind.isDirty}): ${line}`;
    });
    await revertAll();
    await vscode.window.showTextDocument(document, vscode.ViewColumn.One);

    await step('Insert Control command', async () => {
        const e = await vscode.window.showTextDocument(document, vscode.ViewColumn.One);
        const caret = find(document, '', '<Button x:Name="OkButton"');
        e.selection = new vscode.Selection(caret, caret);
        const before = document.getText();
        const command = vscode.commands.executeCommand('xamlpane.insertControl');
        await sleep(3000);
        await vscode.commands.executeCommand('workbench.action.acceptSelectedQuickOpenItem');
        await command;
        await until('insertion', () => document.getText() !== before, 10);
        const after = document.getText();
        let i = 0;
        while (after[i] === before[i]) i++;
        return 'inserted: ' + JSON.stringify(after.substr(i, after.length - before.length));
    });
    await revertAll();

    await step('document symbols / colours / semantic tokens', async () => {
        const symbols = await vscode.commands.executeCommand('vscode.executeDocumentSymbolProvider', uri);
        const colors = await vscode.commands.executeCommand('vscode.executeDocumentColorProvider', uri);
        const tokens = await vscode.commands.executeCommand('vscode.provideDocumentSemanticTokens', uri);
        if (!symbols.length || !colors.length || !tokens || !tokens.data.length) throw new Error('missing');
        return `root=${symbols[0].name} children=${symbols[0].children.length} colors=${colors.length} tokens=${tokens.data.length / 5}`;
    });

    await step('style indicators (inlay hints) + setting', async () => {
        const all = new vscode.Range(0, 0, document.lineCount, 0);
        const hints = await until('inlay hints', async () => {
            const h = await vscode.commands.executeCommand('vscode.executeInlayHintProvider', uri, all);
            return h && h.length ? h : null;
        });
        const title = hints.find(h => document.lineAt(h.position.line).text.includes('Classes="title"'));
        if (!title) throw new Error('no hint on the title: lines ' + hints.map(h => h.position.line + 1).join(','));
        const part = title.label[0];
        if (part.value !== 'S' || !part.tooltip.value.includes('TextBlock.title')) throw new Error(JSON.stringify(part));
        const settings = vscode.workspace.getConfiguration('xamlpane');
        await settings.update('styleIndicators.enabled', false, vscode.ConfigurationTarget.Global);
        try {
            await until('hints switched off', async () => (await vscode.commands.executeCommand('vscode.executeInlayHintProvider', uri, all)).length === 0, 10);
        } finally {
            await settings.update('styleIndicators.enabled', undefined, vscode.ConfigurationTarget.Global);
        }
        await until('hints back', async () => (await vscode.commands.executeCommand('vscode.executeInlayHintProvider', uri, all)).length > 0, 10);
        return `${hints.length} hints on lines ${hints.map(h => h.position.line + 1).join(',')}; tooltip: ${part.tooltip.value.replace(/\s+/g, ' ')}`;
    });

    await step('diagnostics setting', async () => {
        const settings = vscode.workspace.getConfiguration('xamlpane');
        await settings.update('diagnostics.enabled', false, vscode.ConfigurationTarget.Global);
        try {
            editor = await ed();
            await editor.edit(b => b.insert(find(document, 'Text="{Binding Title}"'), ' Foregroud="Red"'));
            await sleep(2500);
            const off = vscode.languages.getDiagnostics(uri).length;
            if (off !== 0) throw new Error('diagnostics although switched off: ' + off);
        } finally {
            await settings.update('diagnostics.enabled', undefined, vscode.ConfigurationTarget.Global);
        }
        await until('diagnostics after enabling', () => vscode.languages.getDiagnostics(uri).some(d => d.code === 'XP002'), 10);
        return 'off: 0 problems; on again: XP002';
    });
    await revertAll();

    await step('toolbox view + insert by click', async () => {
        const api = vscode.extensions.all.find(e => e.packageJSON.name === 'xamlpane').exports;
        editor = await ed();
        const items = await api.toolbox.load();
        const categories = [...new Set(items.map(i => i.category))];
        const badge = items.find(i => i.name === 'Badge');
        if (!items.some(i => i.fullName === 'Avalonia.Controls.Button') || !badge) throw new Error('items: ' + items.length);
        const caret = find(document, '', '<Button x:Name="OkButton"');
        editor.selection = new vscode.Selection(caret, caret);
        // What a click on a toolbox item runs.
        await vscode.commands.executeCommand('xamlpane.insertControl', 'Avalonia.Controls.Slider');
        if (!document.getText().includes('<Slider />')) throw new Error('Slider not inserted');
        return `${items.length} controls in ${categories.length} categories (${categories.slice(0, 6).join(', ')}…); Badge in "${badge.category}"; inserted <Slider />`;
    });
    await revertAll();

    await step('snippets (XAML and C#)', async () => {
        editor = await ed();
        const at = find(document, '', '<StackPanel Grid.Row="1"');
        await editor.edit(b => b.insert(at, 'coldefs\n    '));
        const position = find(document, 'coldefs');
        const list = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider', uri, position);
        const snippet = list.items.find(i => (i.label.label || i.label) === 'coldefs' && i.kind === vscode.CompletionItemKind.Snippet);
        if (!snippet) throw new Error('coldefs not offered');
        editor.selection = new vscode.Selection(position, position);
        await vscode.commands.executeCommand('editor.action.insertSnippet', { name: 'Column definitions' });
        if (!document.getText().includes('<ColumnDefinition Width="Auto" />')) throw new Error('snippet not expanded');
        await revertAll();
        const code = await vscode.workspace.openTextDocument(path.join(root, 'Views', 'DemoView.axaml.cs'));
        const csList = await vscode.commands.executeCommand('vscode.executeCompletionItemProvider', code.uri, new vscode.Position(8, 0));
        const cs = csList.items.filter(i => i.kind === vscode.CompletionItemKind.Snippet && /avalonia|Property/i.test(String(i.detail || '') + (i.label.label || i.label))).map(i => i.label.label || i.label);
        if (cs.length < 4) throw new Error('C# snippets: ' + cs.join(','));
        return `XAML: coldefs expanded; C#: ${cs.join(', ')}`;
    });
    await revertAll();

    await step('new item (user control + templated control)', async () => {
        const views = vscode.Uri.file(path.join(root, 'Views'));
        const created = [];
        try {
            created.push(...await vscode.commands.executeCommand('xamlpane.newItem', views, { template: 'UserControl', name: 'ItTestView' }));
            created.push(...await vscode.commands.executeCommand('xamlpane.newItem', views, { template: 'TemplatedControl', name: 'ItTestControl' }));
            const xaml = fs.readFileSync(path.join(root, 'Views', 'ItTestView.axaml'), 'utf8');
            const cs = fs.readFileSync(path.join(root, 'Views', 'ItTestView.axaml.cs'), 'utf8');
            if (!xaml.includes('x:Class="SampleApp.Views.ItTestView"')) throw new Error(xaml);
            if (!cs.includes('namespace SampleApp.Views') || !cs.includes('partial class ItTestView')) throw new Error(cs);
            if (/\$\w+\$/.test(created.map(f => fs.readFileSync(f, 'utf8')).join(''))) throw new Error('unreplaced template parameter');
            const active = vscode.window.activeTextEditor.document;
            // The new view is a document like any other: the language server answers for it.
            const symbols = await until('symbols of the new file', async () => {
                const r = await vscode.commands.executeCommand('vscode.executeDocumentSymbolProvider', vscode.Uri.file(path.join(root, 'Views', 'ItTestView.axaml')));
                return r && r.length ? r : null;
            }, 10);
            return `${created.map(f => path.basename(f)).join(', ')}; opened ${path.basename(active.fileName)}; root ${symbols[0].name}`;
        } finally {
            await vscode.commands.executeCommand('workbench.action.closeAllEditors');
            for (const f of ['ItTestView.axaml', 'ItTestView.axaml.cs', 'ItTestControl.cs', 'ItTestControl.axaml']) fs.rmSync(path.join(root, 'Views', f), { force: true });
        }
    });

    await step('redundant values: reported and removed together', async () => {
        editor = await ed();
        await editor.edit(b => {
            b.insert(find(document, '<TextBlock Classes="title"'), ' Grid.Row="0" IsVisible="True"');
            b.insert(find(document, '<StackPanel Grid.Row="1" Orientation="Horizontal"'), ' IsEnabled="True"');
        });
        const diagnostics = await until('XP020', () => {
            const d = vscode.languages.getDiagnostics(uri).filter(x => x.code === 'XP020');
            return d.length === 3 ? d : null;
        });
        if (!diagnostics.every(d => d.severity === vscode.DiagnosticSeverity.Information)) throw new Error('severity');
        const actions = await vscode.commands.executeCommand('vscode.executeCodeActionProvider', uri, diagnostics[0].range);
        const all = (actions || []).find(a => a.title === 'Remove all 3 redundant values in the document');
        if (!all) throw new Error('actions: ' + (actions || []).map(a => a.title).join(' | '));
        if (!await vscode.workspace.applyEdit(all.edit)) throw new Error('edit not applied');
        if (document.getText() !== original) throw new Error('the document is not back to the original:\n' + document.getText());
        await until('diagnostics cleared', () => vscode.languages.getDiagnostics(uri).length === 0);
        return `${diagnostics.map(d => d.message).join(' / ')} -> ${all.title}`;
    });
    await revertAll();

    await step('colour schemes (semantic tokens + setting)', async () => {
        const legend = await vscode.commands.executeCommand('vscode.provideDocumentSemanticTokensLegend', uri);
        const tokens = await vscode.commands.executeCommand('vscode.provideDocumentSemanticTokens', uri);
        const counts = {};
        for (let i = 0; i < tokens.data.length; i += 5) {
            const type = legend.tokenTypes[tokens.data[i + 3]];
            counts[type] = (counts[type] || 0) + 1;
        }
        for (const type of ['xamlElement', 'xamlProperty', 'xamlAttachedProperty', 'xamlEvent', 'xamlDirective', 'xamlValue', 'xamlExtension']) {
            if (!counts[type]) throw new Error('no ' + type + ' tokens: ' + JSON.stringify(counts));
        }
        const rules = () => (vscode.workspace.getConfiguration('editor').inspect('semanticTokenColorCustomizations').globalValue || {}).rules || {};
        const settings = vscode.workspace.getConfiguration('xamlpane');
        const before = JSON.stringify(rules());
        await settings.update('colorScheme', 'classic', vscode.ConfigurationTarget.Global);
        let applied;
        try {
            applied = await until('scheme rules', () => rules()['xamlElement:axaml'] ? rules() : null, 10);
        } finally {
            await settings.update('colorScheme', undefined, vscode.ConfigurationTarget.Global);
        }
        await until('scheme rules removed', () => JSON.stringify(rules()) === before, 10);
        return `tokens ${JSON.stringify(counts)}; classic: element ${applied['xamlElement:axaml']}, property ${applied['xamlProperty:axaml']}; removed again`;
    });

    await step('hover pictures (grid cell, thickness)', async () => {
        const hoverText = async position => {
            const hovers = await vscode.commands.executeCommand('vscode.executeHoverProvider', uri, position);
            return (hovers || []).map(h => h.contents.map(c => c.value || c).join('\n')).join('\n');
        };
        const cell = await hoverText(find(document, '<StackPanel Grid.R', 'ow="1"'));
        if (!cell.includes('Grid cell: row 1, column 0') || !cell.includes('data:image/svg+xml;base64,')) throw new Error(cell.substring(0, 300));
        const svg = Buffer.from(/data:image\/svg\+xml;base64,([A-Za-z0-9+\/=]+)/.exec(cell)[1], 'base64').toString('utf8');
        if (!svg.startsWith('<svg') || !svg.includes('fill-opacity="0.45"')) throw new Error(svg.substring(0, 300));
        const margin = await hoverText(find(document, 'Margin="1', '6"'));
        if (!margin.includes('Left 16, Top 16, Right 16, Bottom 16') || !margin.includes('data:image/svg+xml')) throw new Error(margin.substring(0, 300));
        return `grid: ${cell.split('\n').find(l => l.startsWith('Grid cell'))} (svg ${svg.length} chars); margin: ${margin.split('\n').find(l => l.startsWith('Left'))}`;
    });

    await step('hover pictures (path data, image)', async () => {
        // A 1x1 PNG next to the project, referenced by an Image; removed again afterwards.
        const assets = path.join(root, 'Assets');
        const image = path.join(assets, 'it-hover.png');
        const createdDir = !fs.existsSync(assets);
        fs.mkdirSync(assets, { recursive: true });
        fs.writeFileSync(image, Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64'));
        try {
            editor = await ed();
            await editor.edit(b => b.insert(find(document, '', '<StackPanel Grid.Row="1"'),
                '<Path Data="F1 M 0 0 L 20 0 L 10 16 Z" />\n    <Image Source="/Assets/it-hover.png" />\n    '));
            const hoverText = async position => {
                const hovers = await vscode.commands.executeCommand('vscode.executeHoverProvider', uri, position);
                return (hovers || []).map(h => h.contents.map(c => c.value || c).join('\n')).join('\n');
            };
            const shape = await until('path hover', async () => {
                const t = await hoverText(find(document, '<Path Data="F1 M 0', ' 0 L 20'));
                return t.includes('data:image/svg+xml') ? t : null;
            }, 10);
            const svg = Buffer.from(/data:image\/svg\+xml;base64,([A-Za-z0-9+\/=]+)/.exec(shape)[1], 'base64').toString('utf8');
            if (!svg.includes('<path d=" M 0 0 L 20 0 L 10 16 Z"') || !svg.includes('fill-rule="nonzero"') || !svg.includes('viewBox="')) throw new Error(svg);
            const picture = await hoverText(find(document, '<Image Source="/Assets/it-', 'hover.png"'));
            const link = /!\[it-hover\.png\]\((file:[^|)]+)\|width=160\)/.exec(picture);
            if (!link) throw new Error(picture.substring(0, 300));
            if (!fs.existsSync(vscode.Uri.parse(link[1]).fsPath)) throw new Error('the image link does not point at the file: ' + link[1]);
            return `path: ${/viewBox="[^"]+"/.exec(svg)[0]}; image: ${link[1].substring(link[1].lastIndexOf('/') + 1)}`;
        } finally {
            fs.rmSync(image, { force: true });
            if (createdDir) fs.rmSync(assets, { recursive: true, force: true });
        }
    });
    await revertAll();

    await step('new diagnostics (selector type, setter property, duplicate attribute)', async () => {
        editor = await ed();
        await editor.edit(b => {
            b.replace(new vscode.Range(find(document, '<Style Selector="', 'TextBlock.title"'), find(document, '<Style Selector="TextBlock', '.title"')), 'TextBlok');
            b.insert(find(document, '<Setter Property="Opacity', '"'), 'x');
            b.insert(find(document, '<Button x:Name="OkButton" Content="OK"'), ' Content="again"');
        });
        const found = await until('diagnostics', () => {
            const d = vscode.languages.getDiagnostics(uri).filter(x => ['XP011', 'XP014', 'XP015'].includes(x.code));
            return d.length === 3 ? d : null;
        });
        return found.map(d => `${d.code}: ${d.message}`).join(' / ');
    });
    await revertAll();

    await step('document restored', async () => {
        if (document.getText() !== original) throw new Error('document differs from the original');
        return 'unchanged';
    });

    const hold = process.env.XAMLPANE_TEST_HOLD;
    if (hold) {
        await vscode.window.showTextDocument(document, vscode.ViewColumn.One);
        await vscode.commands.executeCommand('xamlpane.showPreview');
        await step('place a control onto the preview', async () => {
            // (40, 30) is the title TextBlock, a child of the Grid: the Slider goes into the Grid, right after it.
            const message = await until('placement', async () => {
                const m = await vscode.commands.executeCommand('xamlpane.placeControl', { fullName: 'Avalonia.Controls.Slider', name: 'Slider' }, { x: 40, y: 30 });
                return m && m.includes('added') ? m : null;
            }, 60);
            const line = document.getText().split('\n').findIndex(l => l.includes('<Slider />'));
            if (line < 0 || !document.lineAt(line - 1).text.includes('<TextBlock Classes="title"')) throw new Error('not after the title: line ' + line);
            const active = vscode.window.activeTextEditor;
            if (!active || active.selection.active.line !== line) throw new Error('caret not on the new element');
            await revertAll();
            return `${message}; line ${line + 1}: ${document.lineAt(line).text.trim() || '(reverted)'}`;
        });
        await step('preview variants and layout checks', async () => {
            const contrast = () => vscode.languages.getDiagnostics(uri).filter(d => d.code === 'XP024');
            const names = await until('variants', async () => {
                const n = await vscode.commands.executeCommand('xamlpane.previewVariants', true);
                return n && n.length ? n : null;
            });
            const found = await until('layout diagnostics', () => contrast().length ? contrast() : null);
            const line = document.lineAt(found[0].range.start.line).text.trim();
            await vscode.commands.executeCommand('xamlpane.previewVariants', false);
            await until('layout diagnostics to go away', () => contrast().length === 0);
            return `${names.length}: ${names.join(', ')} | ${found[0].message} at ${line}`;
        });
        await step('move and resize elements in the preview', async () => {
            // Each action: what a drag in the preview sends, retried while the preview is still catching up.
            const design = async args => until('design ' + args.action, async () => {
                const m = await vscode.commands.executeCommand('xamlpane.previewDesign', args);
                return m && !/still updating|not running|No element/.test(m) ? m : null;
            }, 60);
            const line = marker => document.getText().split('\n').find(l => l.includes(marker)) || '';
            const done = [];

            // The OK button (88, 62), by its right handle: a Width.
            done.push(await design({ action: 'resize', x: 88, y: 62, width: 120.4 }));
            if (!line('x:Name="OkButton"').includes('Width="120"')) throw new Error('resize: ' + line('x:Name="OkButton"'));
            await revertAll();

            // The OK button dropped onto the left half of the first child of its (horizontal) StackPanel: it becomes the first.
            done.push(await design({ action: 'move', x: 88, y: 62, dx: -64, dy: 0, dropX: 18, dropY: 62 }));
            const lines = document.getText().split('\n');
            const button = lines.findIndex(l => l.includes('x:Name="OkButton"'));
            if (!lines[button - 1].includes('<StackPanel Grid.Row="1"') || !lines[button + 1].includes('{Binding Person.Name}')) throw new Error('reorder: line ' + (button + 1));
            await revertAll();

            // The title (40, 30) is a child of the Grid: its Margin is shifted.
            done.push(await design({ action: 'move', x: 40, y: 30, dx: 10, dy: 5 }));
            if (!line('Classes="title"').includes('Margin="10,5,-10,-5"')) throw new Error('margin: ' + line('Classes="title"'));
            await revertAll();
            return done.join(' | ');
        });
        record('preview shown, holding', true, hold);
        while (!fs.existsSync(hold)) {
            // "<hold>.xaml" appearing: its content replaces the document (unsaved), like typing it.
            if (fs.existsSync(hold + '.xaml')) {
                const text = fs.readFileSync(hold + '.xaml', 'utf8');
                fs.unlinkSync(hold + '.xaml');
                const e = await ed();
                await e.edit(b => b.replace(new vscode.Range(document.positionAt(0), document.positionAt(document.getText().length)), text));
            }
            // "<hold>.cmd.json" appearing: {"command": ..., "args": [...]} is executed.
            if (fs.existsSync(hold + '.cmd.json')) {
                const request = JSON.parse(fs.readFileSync(hold + '.cmd.json', 'utf8'));
                fs.unlinkSync(hold + '.cmd.json');
                if (request.setting) await vscode.workspace.getConfiguration('xamlpane').update(request.setting, request.value, vscode.ConfigurationTarget.Global);
                else await vscode.commands.executeCommand(request.command, ...(request.args || []));
            }
            await sleep(500);
        }
        await revertAll();
    }

    const failed = results.filter(r => !r.ok);
    if (failed.length) throw new Error(failed.length + ' step(s) failed: ' + failed.map(f => f.name).join(', '));
};
