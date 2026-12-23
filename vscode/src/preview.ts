import * as path from 'path';
import * as vscode from 'vscode';
import { LanguageClient, WorkspaceEdit as LspWorkspaceEdit } from 'vscode-languageclient/node';

interface FrameParams { uri: string; width: number; height: number; scale: number; data: string }
interface StatusParams { uri: string; status: string; host?: string; message?: string; line?: number; character?: number; url?: string }
interface PickResult {
    error?: string; line?: number; character?: number; endLine?: number; endCharacter?: number;
    type?: string; name?: string; x?: number; y?: number; width?: number; height?: number;
}
interface LocateResult { stale?: boolean; name?: string; rects?: { x: number; y: number; width: number; height: number }[] }
interface VariantsParams { uri: string; names: string[]; cultures: string[] }
interface VariantParams { uri: string; index: number; name: string; [key: string]: unknown }
interface HostItem { path: string; name: string; current: boolean }
interface Size { width: number; height: number }
interface DesignRequest { line: number; character: number; dx?: number; dy?: number; dropX?: number; dropY?: number; width?: number; height?: number; expectX?: number; expectY?: number }

/** Device sizes the design can be previewed at (the same list as in the Visual Studio extension). */
const formFactors: { name: string; size?: Size }[] = [
    { name: 'Design size' },
    { name: 'Small phone', size: { width: 360, height: 640 } },
    { name: 'Phone', size: { width: 390, height: 844 } },
    { name: 'Tablet', size: { width: 820, height: 1180 } },
    { name: '720p', size: { width: 1280, height: 720 } },
    { name: '1080p', size: { width: 1920, height: 1080 } },
    { name: '4K', size: { width: 3840, height: 2160 } },
];

/** Largest picture in the Variants view (CSS pixels). */
const variantPicture: Size = { width: 400, height: 300 };

/**
 * The live preview: a webview beside the editor that draws the frames the language server forwards from the Avalonia
 * designer host, sends pointer input back, and goes to an element's markup on Ctrl+Click.
 */
export class PreviewPanel {
    private static current: PreviewPanel | undefined;
    private static state: vscode.Memento | undefined;

    static register(context: vscode.ExtensionContext, withClient: () => Promise<LanguageClient | undefined>): void {
        PreviewPanel.state = context.globalState;
        let hooked = false;
        const ensureHooks = (client: LanguageClient): void => {
            if (hooked) {
                return;
            }
            hooked = true;
            client.onNotification('xamlpane/preview/frame', (p: FrameParams) => PreviewPanel.current?.onFrame(p));
            client.onNotification('xamlpane/preview/status', (p: StatusParams) => PreviewPanel.current?.onStatus(p));
            client.onNotification('xamlpane/preview/variants', (p: VariantsParams) => PreviewPanel.current?.onVariants(p));
            client.onNotification('xamlpane/preview/variant', (p: VariantParams) => PreviewPanel.current?.onVariant(p));
        };

        context.subscriptions.push(
            vscode.commands.registerCommand('xamlpane.showPreview', async () => {
                const editor = vscode.window.activeTextEditor;
                if (!editor || editor.document.languageId !== 'axaml') {
                    void vscode.window.showInformationMessage('XamlPane: open an .axaml file to preview it.');
                    return;
                }
                const client = await withClient();
                if (!client) {
                    void vscode.window.showErrorMessage('XamlPane: the language server is not running (see "XamlPane: Show Log").');
                    return;
                }
                ensureHooks(client);
                if (PreviewPanel.current) {
                    PreviewPanel.current.show(editor.document);
                } else {
                    PreviewPanel.current = new PreviewPanel(client, editor.document);
                }
            }),
            vscode.commands.registerCommand('xamlpane.restartPreview', () => PreviewPanel.current?.restart()),
            // For tests and key bindings: pick the element at (x, y), then move it by (dx, dy) / drop it at (dropX, dropY),
            // or resize it to width / height. Returns what was done.
            vscode.commands.registerCommand('xamlpane.previewDesign', async (args: { action: 'move' | 'resize'; x: number; y: number } & Partial<DesignRequest>) => {
                const panel = PreviewPanel.current;
                if (!panel || !args) {
                    return undefined;
                }
                const pick = await panel.client.sendRequest<PickResult | null>('xamlpane/preview/pick', { uri: panel.uri, x: args.x, y: args.y });
                if (!pick || pick.error || pick.line === undefined) {
                    return pick?.error ?? 'No element found.';
                }
                const { action, x, y, ...rest } = args;
                void x; void y;
                return panel.design(action, { ...rest, line: pick.line, character: pick.character ?? 0 });
            }),
            // "Place in Preview" on a toolbox item (or with {fullName, name}): the next click in the preview puts it there.
            vscode.commands.registerCommand('xamlpane.placeControl', (item?: { fullName: string; name: string }, at?: { x: number; y: number }) => {
                if (!item?.fullName) {
                    return undefined;
                }
                if (!PreviewPanel.current) {
                    void vscode.window.showInformationMessage('XamlPane: show the preview first (XamlPane: Show Preview).');
                    return undefined;
                }
                // With a position (tests, key bindings) it is placed right away.
                return at ? PreviewPanel.current.place(item.fullName, at.x, at.y) : PreviewPanel.current.arm(item.fullName, item.name);
            }),
            // The document in several themes, sizes, text sizes and languages at once. Returns the names of the variants (tests).
            vscode.commands.registerCommand('xamlpane.previewVariants', async (show?: boolean) => {
                const panel = PreviewPanel.current;
                if (!panel) {
                    void vscode.window.showInformationMessage('XamlPane: show the preview first (XamlPane: Show Preview).');
                    return undefined;
                }
                panel.panel.reveal(undefined, true);
                return panel.showVariants(show ?? !panel.variantsShown);
            }),
            // For tests and key bindings: the same as using the toolbar.
            vscode.commands.registerCommand('xamlpane.previewOptions', (options: object) => PreviewPanel.current?.panel.webview.postMessage({ type: 'set', ...options })),
        );
    }

    private readonly panel: vscode.WebviewPanel;
    private document: vscode.TextDocument;
    private ready = false;
    private devicePixelRatio = 1;
    private zoom = 1;
    private theme: string;
    private size: Size | null = null;
    private host: string | undefined;
    private armed: string | undefined;
    private ownEdit = false;
    private frameWaiters: (() => void)[] = [];
    // Preview ↔ source: the element at the caret is outlined in the preview.
    private locateTimer: ReturnType<typeof setTimeout> | undefined;
    private locateReveal = false;     // the caret moved: scroll the preview to its element
    private locateAfterFrame = false; // the preview changed: outline the caret's element again after the next frame
    private locateRequest = 0;
    private variantsShown = false;

    private constructor(readonly client: LanguageClient, document: vscode.TextDocument) {
        this.document = document;
        const config = vscode.workspace.getConfiguration('xamlpane');
        this.theme = config.get<string>('preview.theme') ?? 'None';
        this.panel = vscode.window.createWebviewPanel('xamlpane.preview', this.title(), { viewColumn: vscode.ViewColumn.Beside, preserveFocus: true },
            { enableScripts: true, retainContextWhenHidden: true });
        this.panel.webview.html = html(this.panel.webview, this.theme, config.get<string>('preview.defaultZoom') ?? 'fit',
            config.get<string>('preview.click') === 'interact' ? 'interact' : 'select');
        this.panel.webview.onDidReceiveMessage(m => void this.onMessage(m));
        // A selection frame shows where an element was: any other edit of the document makes it stale.
        const edits = vscode.workspace.onDidChangeTextDocument(e => {
            if (e.document === this.document && !this.ownEdit && e.contentChanges.length > 0) {
                void this.panel.webview.postMessage({ type: 'deselect' });
            }
        });
        const carets = vscode.window.onDidChangeTextEditorSelection(e => {
            if (e.textEditor.document === this.document) {
                this.scheduleLocate(true);
            }
        });
        this.panel.onDidDispose(() => {
            edits.dispose();
            carets.dispose();
            clearTimeout(this.locateTimer);
            void this.client.sendRequest('xamlpane/preview/stop', { uri: this.uri }).then(undefined, () => undefined);
            if (PreviewPanel.current === this) {
                PreviewPanel.current = undefined;
            }
        });
    }

    get uri(): string {
        return this.document.uri.toString();
    }

    private title(): string {
        return `Preview ${path.basename(this.document.fileName)}`;
    }

    private get scale(): number {
        return this.devicePixelRatio * this.zoom;
    }

    /** Shows the panel, switching it to another document when needed. */
    show(document: vscode.TextDocument): void {
        if (document.uri.toString() !== this.uri) {
            void this.client.sendRequest('xamlpane/preview/stop', { uri: this.uri });
            this.document = document;
            this.host = undefined;
            this.panel.title = this.title();
            void this.panel.webview.postMessage({ type: 'clear' });
            void this.start();
        }
        this.panel.reveal(undefined, true);
    }

    /** The next click in the preview places a control of this type there. */
    arm(type: string, label: string): void {
        this.armed = type;
        this.panel.reveal(undefined, false);
        void this.panel.webview.postMessage({ type: 'arm', label });
    }

    /** Adds a control at a point of the preview: into the panel under it, after the element that was hit. */
    async place(type: string, x: number, y: number): Promise<string> {
        const result = await this.client.sendRequest<{ error?: string; message?: string; edit?: LspWorkspaceEdit; newOffset?: number }>(
            'xamlpane/preview/place', { uri: this.uri, x, y, type });
        if (!result || result.error || !result.edit) {
            const text = result?.error ?? 'It could not be placed.';
            void this.panel.webview.postMessage({ type: 'notice', text });
            return text;
        }
        await vscode.workspace.applyEdit(await this.client.protocol2CodeConverter.asWorkspaceEdit(result.edit));
        void this.panel.webview.postMessage({ type: 'notice', text: result.message ?? '' });
        if (result.newOffset !== undefined && result.newOffset >= 0) {
            const position = this.document.positionAt(result.newOffset);
            await this.reveal(position.line, position.character);
        }
        return result.message ?? '';
    }

    restart(): void {
        void this.panel.webview.postMessage({ type: 'clear' });
        void this.start();
    }

    private async start(): Promise<void> {
        if (!this.ready) {
            return;
        }
        const uri = this.uri;
        await this.client.sendRequest('xamlpane/preview/start', { uri, scale: this.scale, theme: this.theme, size: this.size, host: this.host });
        if (this.variantsShown) {
            await this.showVariants(true);
        }
        // Which applications can host this document (more than one: the toolbar offers the choice).
        const hosts = await this.client.sendRequest<HostItem[]>('xamlpane/hosts', { uri });
        if (uri === this.uri) {
            void this.panel.webview.postMessage({ type: 'hosts', items: hosts ?? [] });
        }
    }

    private onFrame(p: FrameParams): void {
        if (p.uri === this.uri) {
            for (const resolve of this.frameWaiters.splice(0)) {
                resolve();
            }
            void this.panel.webview.postMessage({ type: 'frame', width: p.width, height: p.height, scale: p.scale, data: p.data });
            if (this.locateAfterFrame) {
                this.locateAfterFrame = false;
                this.scheduleLocate(false);
            }
        }
    }

    private onStatus(p: StatusParams): void {
        if (p.uri !== this.uri) {
            return;
        }
        void this.panel.webview.postMessage({ type: 'status', status: p.status, message: p.message, line: p.line, character: p.character });
        if (p.status === 'live') {
            this.locateAfterFrame = true;
        }
    }

    private async showVariants(show: boolean, selection?: string): Promise<string[]> {
        this.variantsShown = show;
        if (selection !== undefined) {
            await PreviewPanel.state?.update('variants', selection);
        }
        const result = await this.client.sendRequest<{ selection?: string; cultures?: string[]; names?: string[] } | null>('xamlpane/preview/variants', {
            uri: this.uri, show, selection: PreviewPanel.state?.get<string>('variants'),
            maxWidth: variantPicture.width * this.devicePixelRatio, maxHeight: variantPicture.height * this.devicePixelRatio, scale: this.devicePixelRatio,
        });
        void this.panel.webview.postMessage({ type: 'showVariants', show, selection: result?.selection, cultures: result?.cultures });
        return result?.names ?? [];
    }

    private onVariants(p: VariantsParams): void {
        if (p.uri === this.uri) {
            void this.panel.webview.postMessage({ type: 'variants', names: p.names, cultures: p.cultures });
        }
    }

    private onVariant(p: VariantParams): void {
        if (p.uri === this.uri) {
            void this.panel.webview.postMessage({ ...p, type: 'variant' });
        }
    }

    private get syncWithSource(): boolean {
        return vscode.workspace.getConfiguration('xamlpane').get<boolean>('preview.syncWithSource') ?? true;
    }

    private get showElementNames(): boolean {
        return vscode.workspace.getConfiguration('xamlpane').get<boolean>('preview.showElementNames') ?? true;
    }

    private scheduleLocate(reveal: boolean): void {
        this.locateReveal ||= reveal;
        clearTimeout(this.locateTimer);
        this.locateTimer = setTimeout(() => {
            const revealNow = this.locateReveal;
            this.locateReveal = false;
            void this.locate(revealNow);
        }, 120);
    }

    /** Outlines in the preview the element the caret is in (or its nearest ancestor the preview shows). */
    private async locate(reveal: boolean): Promise<void> {
        const editor = vscode.window.visibleTextEditors.find(e => e.document === this.document);
        if (!this.syncWithSource || !editor) {
            void this.panel.webview.postMessage({ type: 'source', rects: [] });
            return;
        }
        const request = ++this.locateRequest;
        const caret = editor.selection.active;
        const result = await this.client.sendRequest<LocateResult | null>('xamlpane/preview/locate', { uri: this.uri, line: caret.line, character: caret.character })
            .then(r => r, () => null);
        if (request !== this.locateRequest) {
            return;
        }
        if (result?.stale) {
            this.locateAfterFrame = true; // the preview is behind the editor: try again once it has caught up
            this.locateReveal ||= reveal;
            return;
        }
        void this.panel.webview.postMessage({ type: 'source', rects: result?.rects ?? [], label: result?.name ?? '', reveal, names: this.showElementNames });
    }

    private async onMessage(m: { type: string; [key: string]: unknown }): Promise<void> {
        switch (m.type) {
            case 'ready':
                this.ready = true;
                this.devicePixelRatio = Number(m.devicePixelRatio) || 1;
                this.zoom = Number(m.zoom) || 1;
                await this.start();
                break;
            case 'options':
                this.zoom = Number(m.zoom) || 1;
                this.theme = String(m.theme ?? this.theme);
                this.size = (m.size as Size | null) ?? null;
                this.devicePixelRatio = Number(m.devicePixelRatio) || this.devicePixelRatio;
                await this.client.sendRequest('xamlpane/preview/options', { uri: this.uri, scale: this.scale, theme: this.theme, size: this.size });
                break;
            case 'host':
                this.host = String(m.path);
                this.restart();
                break;
            case 'restart':
                this.restart();
                break;
            case 'variants':
                await this.showVariants(m.show === true, m.selection as string | undefined);
                break;
            case 'place':
                if (this.armed) {
                    const type = this.armed;
                    this.armed = undefined;
                    await this.place(type, Number(m.x), Number(m.y));
                }
                break;
            case 'disarm':
                this.armed = undefined;
                break;
            case 'build':
                await this.client.sendRequest('xamlpane/preview/build', { uri: this.uri });
                break;
            case 'log':
                this.client.outputChannel.show();
                break;
            case 'input':
                void this.client.sendRequest('xamlpane/preview/input', { uri: this.uri, ...(m.event as object) });
                // A click or a key may change the layout (an expander opens...): the caret's outline follows.
                if ((m.event as { kind?: string }).kind !== 'move') {
                    this.locateAfterFrame = true;
                }
                break;
            case 'click': {
                // Interact: a plain click (the application gets it too) selects the clicked element's markup, the focus stays here.
                if (!this.syncWithSource) {
                    break;
                }
                const result = await this.client.sendRequest<PickResult | null>('xamlpane/preview/pick', { uri: this.uri, x: m.x, y: m.y });
                if (result && !result.error && result.line !== undefined) {
                    await this.reveal(result.line, result.character ?? 0, true, result);
                }
                break;
            }
            case 'pick': {
                const result = await this.client.sendRequest<PickResult | null>('xamlpane/preview/pick', { uri: this.uri, x: m.x, y: m.y });
                if (!result || result.error || result.line === undefined) {
                    void this.panel.webview.postMessage({ type: 'notice', text: result?.error ?? 'No element found.' });
                    void this.panel.webview.postMessage({ type: 'deselect' });
                    break;
                }
                this.select(result);
                // Select mode: the focus stays in the preview (Esc deselects), like on a design surface.
                await this.reveal(result.line, result.character ?? 0, m.keepFocus === true, result);
                break;
            }
            case 'move':
            case 'resize':
                await this.design(m.type, m as unknown as DesignRequest);
                break;
            case 'goto':
                await this.reveal(Number(m.line), Number(m.character));
                break;
        }
    }

    /** Shows the selection frame (with its handles) around a picked element. */
    private select(result: PickResult): void {
        void this.panel.webview.postMessage({
            type: 'highlight', x: result.x, y: result.y, width: result.width, height: result.height, label: result.name ?? result.type,
            line: result.line, character: result.character ?? 0, names: this.showElementNames,
        });
    }

    /**
     * The selected element was dragged (move) or one of its handles was (resize): the language server works out the
     * edit, it is applied, and the element is selected again where it is now.
     */
    async design(action: 'move' | 'resize', request: DesignRequest): Promise<string> {
        const result = await this.client.sendRequest<{ error?: string; message?: string; edit?: LspWorkspaceEdit; newOffset?: number }>(
            `xamlpane/preview/${action}`, { uri: this.uri, ...request });
        if (!result || result.error || !result.edit) {
            const text = result?.error ?? 'It could not be changed.';
            void this.panel.webview.postMessage({ type: 'notice', text });
            void this.panel.webview.postMessage({ type: 'reselect' }); // the frame goes back to where the element is
            return text;
        }
        const nextFrame = new Promise<void>(resolve => {
            this.frameWaiters.push(resolve);
            setTimeout(resolve, 4000);
        });
        this.ownEdit = true;
        try {
            await vscode.workspace.applyEdit(await this.client.protocol2CodeConverter.asWorkspaceEdit(result.edit));
        } finally {
            this.ownEdit = false;
        }
        void this.panel.webview.postMessage({ type: 'notice', text: result.message ?? '' });
        const moved = result.newOffset !== undefined && result.newOffset >= 0 ? this.document.positionAt(result.newOffset) : undefined;
        if (moved) {
            await this.reveal(moved.line, moved.character, true);
        }
        // Select it again once the preview shows the change: it is the element at the expected point if that is
        // the one whose markup is at the new position.
        await nextFrame;
        let reselected = false;
        for (let attempt = 0; attempt < 6 && moved && request.expectX !== undefined && !reselected; attempt++) {
            const pick = await this.client.sendRequest<PickResult | null>('xamlpane/preview/pick', { uri: this.uri, x: request.expectX, y: request.expectY });
            if (pick && !pick.error && pick.line === moved.line && (pick.character ?? 0) === moved.character) {
                this.select(pick);
                reselected = true;
            } else {
                await new Promise(resolve => setTimeout(resolve, 250));
            }
        }
        if (!reselected) {
            void this.panel.webview.postMessage({ type: 'deselect' });
        }
        return result.message ?? '';
    }

    /**
     * Puts the caret at a position of the previewed document, in the editor that shows it; with <c>end</c> the whole
     * element up to there is selected (the caret stays on its start tag).
     */
    private async reveal(line: number, character: number, keepFocus = false, end?: { endLine?: number; endCharacter?: number }): Promise<void> {
        const position = new vscode.Position(line, character);
        const shown = vscode.window.visibleTextEditors.find(e => e.document.uri.toString() === this.uri);
        const editor = await vscode.window.showTextDocument(this.document, { viewColumn: shown?.viewColumn ?? vscode.ViewColumn.One, preserveFocus: keepFocus });
        const anchor = end?.endLine !== undefined ? new vscode.Position(end.endLine, end.endCharacter ?? 0) : position;
        editor.selection = new vscode.Selection(anchor, position);
        editor.revealRange(new vscode.Range(position, position), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
    }
}

function html(webview: vscode.Webview, theme: string, defaultZoom: string, click: 'select' | 'interact'): string {
    const nonce = Array.from({ length: 32 }, () => 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'[Math.floor(Math.random() * 62)]).join('');
    const option = (value: string, label: string, selected: string): string => `<option value="${value}"${value === selected ? ' selected' : ''}>${label}</option>`;
    const zooms = [0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3];
    const zoom = zooms.map(String).includes(defaultZoom) ? defaultZoom : 'fit';
    const sizes = formFactors.map((f, i) => option(String(i), f.size ? `${f.name} (${f.size.width}×${f.size.height})` : f.name, '0')).join('');
    return `<!DOCTYPE html>
<html>
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}'; img-src ${webview.cspSource} data:;">
<style nonce="${nonce}">
  html, body { height: 100%; margin: 0; padding: 0; }
  body { display: flex; flex-direction: column; color: var(--vscode-foreground); font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); }
  #toolbar { display: flex; align-items: center; gap: 6px; padding: 4px 8px; border-bottom: 1px solid var(--vscode-panel-border); flex-wrap: wrap; }
  #dot { width: 8px; height: 8px; border-radius: 50%; background: gray; }
  select, button { color: var(--vscode-foreground); background: var(--vscode-dropdown-background); border: 1px solid var(--vscode-dropdown-border); padding: 1px 6px; font: inherit; }
  button { cursor: pointer; }
  button:disabled { opacity: .4; cursor: default; }
  #host { max-width: 160px; }
  #notice { opacity: .8; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
  #surface { flex: 1; overflow: auto; display: flex; }
  #stage { position: relative; margin: auto; }
  canvas { display: block; }
  #highlight { position: absolute; border: 2px solid var(--vscode-focusBorder); display: none; box-sizing: border-box; cursor: move; }
  #highlight i { position: absolute; width: 9px; height: 9px; background: var(--vscode-focusBorder); border: 1px solid var(--vscode-editor-background); box-sizing: border-box; }
  #highlight .e { right: -6px; top: calc(50% - 4px); cursor: ew-resize; }
  #highlight .s { bottom: -6px; left: calc(50% - 4px); cursor: ns-resize; }
  #highlight .se { right: -6px; bottom: -6px; cursor: nwse-resize; }
  #ghost { position: absolute; border: 1px dashed var(--vscode-focusBorder); background: color-mix(in srgb, var(--vscode-focusBorder) 15%, transparent); pointer-events: none; display: none; box-sizing: border-box; }
  #highlight span { position: absolute; left: -2px; top: -18px; background: var(--vscode-focusBorder); color: var(--vscode-button-foreground); font-size: 11px; padding: 0 4px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; box-sizing: border-box; }
  #source { position: absolute; left: 0; top: 0; pointer-events: none; }
  #source div { position: absolute; box-sizing: border-box; border: 1px dashed var(--vscode-focusBorder); background: color-mix(in srgb, var(--vscode-focusBorder) 12%, transparent); }
  #source span { position: absolute; left: -1px; top: -15px; background: var(--vscode-focusBorder); color: var(--vscode-button-foreground); font-size: 10px; padding: 0 3px; white-space: nowrap; opacity: .85; overflow: hidden; text-overflow: ellipsis; box-sizing: border-box; }
  #placeholder { margin: auto; padding: 16px; text-align: center; opacity: .8; white-space: pre-wrap; }
  #placeholder a, #error a { color: var(--vscode-textLink-foreground); cursor: pointer; }
  #error { display: none; border-top: 1px solid var(--vscode-panel-border); padding: 6px 8px; white-space: pre-wrap; max-height: 30%; overflow: auto; color: var(--vscode-errorForeground); }
  #error a { margin-left: 8px; }
  #variants { flex: 1; min-height: 0; display: flex; flex-direction: column; --warn: #e86a17; --hint: #4c9be8; }
  #variants[hidden], #surface[hidden] { display: none; }
  #variants header { display: flex; gap: 12px; align-items: center; padding: 6px 12px; }
  #variants details { position: relative; }
  #variants summary { cursor: pointer; list-style: none; padding: 2px 8px; border-radius: 4px; border: 1px solid var(--vscode-button-border, var(--vscode-panel-border)); color: var(--vscode-button-secondaryForeground); background: var(--vscode-button-secondaryBackground); }
  #variants summary:hover { background: var(--vscode-button-secondaryHoverBackground); }
  #conditions { position: absolute; z-index: 1; top: calc(100% + 4px); display: flex; gap: 24px; padding: 10px 14px; white-space: nowrap; border-radius: 6px; background: var(--vscode-editorWidget-background); border: 1px solid var(--vscode-editorWidget-border, var(--vscode-panel-border)); box-shadow: 0 4px 12px var(--vscode-widget-shadow, rgba(0,0,0,.3)); }
  #conditions label { display: flex; align-items: center; gap: 4px; padding: 2px 0; cursor: pointer; }
  #conditions b { display: block; font-weight: normal; opacity: .65; margin-bottom: 4px; }
  #findings { flex: none; max-height: 120px; overflow: auto; padding: 0 6px; }
  .finding { display: flex; align-items: center; gap: 8px; width: 100%; padding: 3px 6px; border: 0; border-radius: 4px; background: none; color: var(--vscode-foreground); font: inherit; text-align: left; cursor: pointer; }
  .finding:hover, .finding:focus-visible { background: var(--vscode-list-hoverBackground); }
  .finding::before { content: ''; flex: none; width: 8px; height: 8px; border-radius: 50%; background: var(--hint); }
  .finding.warning::before { background: var(--warn); }
  .finding span { flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .finding small { flex: none; opacity: .65; font-size: inherit; }
  #cards { flex: 1; min-height: 0; overflow: auto; padding: 0 12px 12px; }
  #cards h3 { margin: 14px 0 8px; font-size: inherit; font-weight: 600; }
  .row { display: flex; flex-wrap: wrap; gap: 16px 20px; align-items: flex-start; }
  .card { padding: 0; border: 0; background: none; color: var(--vscode-foreground); font: inherit; text-align: left; cursor: pointer; }
  .card .picture { position: relative; width: fit-content; border-radius: 6px; overflow: hidden; box-shadow: 0 0 0 1px var(--vscode-panel-border); }
  .card:hover .picture, .card:focus-visible .picture { box-shadow: 0 0 0 2px var(--vscode-focusBorder); }
  .card canvas { display: block; }
  .card .failed { width: 220px; padding: 12px; }
  .card .caption { display: flex; align-items: center; gap: 6px; margin-top: 6px; }
  .card .caption small { opacity: .65; font-size: inherit; }
  .card .caption em { min-width: 14px; height: 14px; line-height: 14px; box-sizing: border-box; padding: 0 4px; border-radius: 7px; background: var(--warn); color: #fff; font: 600 10px/14px var(--vscode-font-family); text-align: center; }
  .mark { position: absolute; box-sizing: border-box; border: 1px solid var(--hint); border-radius: 2px; background: color-mix(in srgb, var(--hint) 16%, transparent); display: none; pointer-events: none; }
  .mark.warning { border-color: var(--warn); background: color-mix(in srgb, var(--warn) 16%, transparent); }
  .mark.warning, .card:hover .mark, #cards.focus .mark.on { display: block; }
  #cards.focus .mark:not(.on) { display: none; }
  .ctrl canvas { cursor: pointer; }
  .armed canvas { cursor: crosshair; }
</style>
</head>
<body>
  <div id="toolbar">
    <span id="dot"></span><span id="status">Starting…</span>
    <select id="host" title="Application that hosts the preview" hidden></select>
    <button id="mode"></button>
    <select id="zoom" title="Zoom (Ctrl+Wheel)">
      ${option('fit', 'Fit', zoom)}${zooms.map(z => option(String(z), `${z * 100}%`, zoom)).join('')}
    </select>
    <select id="theme" title="Theme variant injected into the preview">
      ${option('None', 'Theme', theme)}${option('Light', 'Light', theme)}${option('Dark', 'Dark', theme)}
    </select>
    <select id="size" title="Form factor: preview the design at a device size">${sizes}</select>
    <button id="rotate" title="Rotate the device size (portrait / landscape)" disabled>⇄</button>
    <button id="showVariants" title="Show the document in several themes, sizes, text sizes and languages at once, and check the layout of each">Variants</button>
    <button id="restart" title="Restart the previewer">↻</button>
    <button id="build" title="Build the application (the preview restarts with the new build)">Build</button>
    <button id="log" title="Show the log">Log</button>
    <span id="notice"></span>
  </div>
  <div id="surface">
    <div id="placeholder">Starting the previewer…</div>
    <div id="stage" hidden><canvas id="canvas"></canvas><div id="source"></div><div id="highlight" title="Drag to move, drag a handle to resize, Esc to deselect"><span></span><i class="e"></i><i class="s"></i><i class="se"></i></div><div id="ghost"></div></div>
  </div>
  <div id="variants" hidden>
    <header><details><summary>Conditions ▾</summary><div id="conditions"></div></details><span id="variantSummary"></span></header>
    <div id="findings"></div>
    <div id="cards"></div>
  </div>
  <div id="error"></div>
<script nonce="${nonce}">
(function () {
  const vscode = acquireVsCodeApi();
  const $ = id => document.getElementById(id);
  const canvas = $('canvas'), stage = $('stage'), surface = $('surface'), placeholder = $('placeholder');
  const ctx = canvas.getContext('2d');
  const formFactors = ${JSON.stringify(formFactors.map(f => f.size ?? null))};
  const zooms = ${JSON.stringify(zooms)};
  let logical = null;      // size of the content in Avalonia units
  let fit = $('zoom').value === 'fit';
  let zoom = fit ? 1 : Number($('zoom').value);   // logical unit -> CSS pixel
  let rotated = false;
  let noticeTimer = 0;

  const statusText = { starting: 'Starting…', building: 'Building…', live: 'Live', error: 'XAML error', needsBuild: 'Build required', unavailable: 'Unavailable', stopped: 'Stopped' };
  const statusColor = { starting: 'goldenrod', building: 'goldenrod', live: 'limegreen', error: 'orangered', needsBuild: 'goldenrod', unavailable: 'orangered', stopped: 'gray' };

  function designSize() {
    const size = formFactors[Number($('size').value)];
    return size && rotated ? { width: size.height, height: size.width } : size;
  }

  function sendOptions() {
    vscode.postMessage({ type: 'options', zoom, theme: $('theme').value, size: designSize(), devicePixelRatio: window.devicePixelRatio });
  }

  // "Fit" shrinks the design to the panel (never enlarges it).
  function updateFit() {
    if (!fit || !logical) return;
    const w = surface.clientWidth - 16, h = surface.clientHeight - 16;
    if (w <= 0 || h <= 0) return;
    const z = Math.max(0.1, Math.min(1, Math.floor(Math.min(w / logical.width, h / logical.height) * 100) / 100));
    if (Math.abs(z - zoom) >= 0.015) { zoom = z; sendOptions(); }
  }

  function layout() {
    if (typeof showSelection === 'function' && selection) showSelection();
    showSource(false);
    if (!logical) return;
    canvas.style.width = (logical.width * zoom) + 'px';
    canvas.style.height = (logical.height * zoom) + 'px';
  }

  let anchor = null;       // where Ctrl+Wheel zooms: the mouse position and the point of the content under it

  // at: the point (client coordinates) that stays in place; without it, the middle of the visible area.
  function setZoom(value, at) {
    const area = surface.getBoundingClientRect();
    const x = at ? at.x : area.left + surface.clientWidth / 2, y = at ? at.y : area.top + surface.clientHeight / 2;
    // The mouse has not moved since the last step: still the same content point, even if it could not be kept in
    // place so far (the design is centered as long as there is nothing to scroll).
    if (!at || !anchor || Math.hypot(anchor.x - x, anchor.y - y) >= 3) {
      const r = canvas.getBoundingClientRect();
      // Content units, not a fraction: the host renders very large frames at a lower scaling, which changes the size of the canvas.
      anchor = logical && r.width && r.height ? { x, y, cx: (x - r.left) * logical.width / r.width, cy: (y - r.top) * logical.height / r.height } : null;
    }
    // A zoom level that is not in the list (Ctrl+Wheel) gets its own, temporary entry.
    const select = $('zoom');
    const custom = select.querySelector('option[data-custom]');
    if (custom) custom.remove();
    fit = value === 'fit';
    if (!fit) {
      zoom = Number(value);
      if (!zooms.includes(zoom)) {
        const o = document.createElement('option');
        o.value = String(zoom); o.textContent = Math.round(zoom * 100) + '%'; o.dataset.custom = '1';
        select.appendChild(o);
      }
    }
    select.value = String(value);
    if (fit) updateFit(); else sendOptions();
    layout();
    if (fit) anchor = null;
    if (!anchor || !logical) return;
    const r = canvas.getBoundingClientRect();
    surface.scrollLeft += r.left + anchor.cx * zoom - anchor.x;
    surface.scrollTop += r.top + anchor.cy * zoom - anchor.y;
  }

  function setSize(index, rotate) {
    $('size').value = String(index);
    rotated = !!rotate && !!formFactors[index];
    $('rotate').disabled = !formFactors[index];
    sendOptions();
  }

  window.addEventListener('message', e => {
    const m = e.data;
    if (m.type === 'frame') {
      const bytes = Uint8ClampedArray.from(atob(m.data), c => c.charCodeAt(0));
      if (canvas.width !== m.width || canvas.height !== m.height) { canvas.width = m.width; canvas.height = m.height; }
      ctx.putImageData(new ImageData(bytes, m.width, m.height), 0, 0);
      logical = { width: m.width / m.scale, height: m.height / m.scale };
      placeholder.hidden = true; stage.hidden = false;
      layout(); updateFit();
    } else if (m.type === 'status') {
      $('status').textContent = statusText[m.status] || m.status;
      $('dot').style.background = statusColor[m.status] || 'gray';
      const error = $('error');
      if (m.status === 'error') {
        error.textContent = (m.line !== undefined ? 'Line ' + (m.line + 1) + ': ' : '') + (m.message || '');
        if (m.line !== undefined) {
          const link = document.createElement('a');
          link.textContent = 'Go to line ' + (m.line + 1);
          link.onclick = () => vscode.postMessage({ type: 'goto', line: m.line, character: m.character || 0 });
          error.appendChild(link);
        }
        error.style.display = 'block';
      } else if (m.status === 'live') {
        error.style.display = 'none';
      } else if (m.message) {
        if (m.status === 'stopped') { error.textContent = m.message; error.style.display = 'block'; }
        else { placeholder.textContent = m.message; placeholder.hidden = false; stage.hidden = true; error.style.display = 'none'; }
      }
    } else if (m.type === 'hosts') {
      const select = $('host');
      select.textContent = '';
      for (const item of m.items) {
        const o = document.createElement('option');
        o.value = item.path; o.textContent = item.name; o.selected = item.current;
        select.appendChild(o);
      }
      select.hidden = m.items.length < 2;
    } else if (m.type === 'set') {
      // The toolbar, driven from outside (the xamlpane.previewOptions command).
      if (m.theme !== undefined) { $('theme').value = m.theme; }
      if (m.size !== undefined) { setSize(Number(m.size), m.rotate); } else if (m.theme !== undefined) { sendOptions(); }
      if (m.zoom !== undefined) { setZoom(m.zoom); }
      if (m.host !== undefined) { vscode.postMessage({ type: 'host', path: m.host }); }
    } else if (m.type === 'arm') {
      armed = true;
      document.body.classList.add('armed');
      $('notice').textContent = 'Click where to put ' + m.label + ' (Esc cancels)';
      clearTimeout(noticeTimer);
    } else if (m.type === 'highlight') {
      // The selected element: its frame stays, with handles, until Esc or another edit of the document.
      selection = { x: m.x, y: m.y, width: m.width, height: m.height, label: m.label || '', line: m.line, character: m.character };
      names = m.names !== false;
      showSelection();
    } else if (m.type === 'source') {
      // The element at the editor's caret (several rectangles for an item template).
      source = { rects: m.rects || [], label: m.label || '' };
      names = m.names !== false;
      showSource(!!m.reveal);
    } else if (m.type === 'deselect') {
      selection = null;
      showSelection();
    } else if (m.type === 'reselect') {
      showSelection();
    } else if (m.type === 'notice') {
      $('notice').textContent = m.text;
      clearTimeout(noticeTimer);
      noticeTimer = setTimeout(() => $('notice').textContent = '', 6000);
    } else if (m.type === 'showVariants') {
      variantsShown = !!m.show;
      $('variants').hidden = !variantsShown;
      surface.hidden = variantsShown;
      $('showVariants').style.fontWeight = variantsShown ? 'bold' : '';
      if (m.cultures) cultures = m.cultures;
      if (m.selection !== undefined) showConditions(m.selection);
      if (!variantsShown) updateFit();
    } else if (m.type === 'variants') {
      if (m.cultures.join() !== cultures.join()) { cultures = m.cultures; showConditions(selectionText()); }
      beginVariants(m.names);
    } else if (m.type === 'variant') {
      showVariant(m);
    } else if (m.type === 'clear') {
      logical = null; stage.hidden = true; placeholder.hidden = false; placeholder.textContent = 'Starting the previewer…';
      $('error').style.display = 'none';
    }
  });

  // ---- the Variants view: the document under several conditions at once
  let variantsShown = false, cultures = [], cards = [];
  const formFactorNames = ${JSON.stringify(formFactors.map(f => f.name))};
  $('showVariants').onclick = () => vscode.postMessage({ type: 'variants', show: !variantsShown });

  // The selection as VariantSelection.Parse reads it: themes;sizes;large;languages.
  function selectionText() {
    const on = group => [...document.querySelectorAll('#conditions input:checked')].filter(i => i.dataset.group === group).map(i => i.value).join(',');
    return [on('theme'), on('size'), on('text'), on('culture')].join(';');
  }
  function showConditions(selection) {
    const [themes, sizes, text, languages] = (selection + ';;;').split(';').map(p => p.split(',').filter(i => i));
    const box = $('conditions');
    box.textContent = '';
    const group = (title, name, items, on) => {
      const column = document.createElement('div'), b = document.createElement('b');
      b.textContent = title;
      column.appendChild(b);
      for (const [value, label] of items) {
        const l = document.createElement('label'), i = document.createElement('input');
        i.type = 'checkbox'; i.value = value; i.dataset.group = name; i.checked = on.includes(value);
        i.onchange = () => vscode.postMessage({ type: 'variants', show: true, selection: selectionText() });
        l.append(i, label);
        column.appendChild(l);
      }
      box.appendChild(column);
    };
    group('Theme', 'theme', [['Light', 'Light'], ['Dark', 'Dark']], themes);
    group('Size', 'size', formFactorNames.map((n, i) => [n, n + (formFactors[i] ? ' (' + formFactors[i].width + '\u00d7' + formFactors[i].height + ')' : '')]), sizes);
    group('Text', 'text', [['large', 'Large (150%)']], text);
    const known = [...new Set([...cultures, ...languages])];
    if (known.length) group('Language', 'culture', known.map(c => [c, c]), languages);
  }
  // A click elsewhere closes the conditions.
  document.addEventListener('mousedown', e => {
    const details = document.querySelector('#variants details');
    if (details.open && !details.contains(e.target)) details.open = false;
  });
  // "Phone · Dark · ..." -> the live preview at that size and theme.
  function openVariant(name) {
    const parts = name.split(' \u00b7 ');
    $('theme').value = parts.includes('Dark') ? 'Dark' : parts.includes('Light') ? 'Light' : 'None';
    vscode.postMessage({ type: 'variants', show: false });
    setSize(Math.max(0, formFactorNames.indexOf(parts[0])), false);
  }
  const make = (tag, className, text) => {
    const e = document.createElement(tag);
    if (className) e.className = className;
    if (text !== undefined) e.textContent = text;
    return e;
  };
  // One section per theme / text size / language, with the sizes side by side.
  function beginVariants(names) {
    if (cards.map(c => c.name).join('|') !== names.join('|')) {
      $('cards').textContent = '';
      const rows = new Map();
      cards = names.map(name => {
        const parts = name.split(' \u00b7 '), section = parts.slice(1).join(' \u00b7 ') || 'Default theme';
        if (!rows.has(section)) {
          const row = make('div', 'row');
          $('cards').append(make('h3', '', section), row);
          rows.set(section, row);
        }
        const element = make('button', 'card');
        element.title = 'Show this variant in the live preview';
        element.setAttribute('aria-label', name);
        element.onclick = () => openVariant(name);
        rows.get(section).appendChild(element);
        return { name, size: parts[0], element, pending: true, issues: [], failed: false };
      });
    }
    // New pictures are on their way: the old ones stay until they arrive.
    for (const c of cards) c.pending = true;
    summarize();
  }
  const issueKey = i => i.code + '@' + (i.line === undefined ? i.message : i.line + ':' + i.character);
  function showVariant(m) {
    const card = cards[m.index];
    if (!card || card.name !== m.name) return;
    card.pending = false;
    card.failed = !!m.error;
    card.issues = m.issues || [];
    card.element.textContent = '';
    const picture = make('div', 'picture'), caption = make('div', 'caption');
    caption.append(make('span', '', card.size));
    if (m.error) {
      picture.append(make('div', 'failed', m.error));
    } else {
      const c = document.createElement('canvas');
      c.width = m.width; c.height = m.height;
      const w = m.width / devicePixelRatio, h = m.height / devicePixelRatio, s = m.scale / devicePixelRatio;
      c.style.width = w + 'px'; c.style.height = h + 'px';
      c.getContext('2d').putImageData(new ImageData(Uint8ClampedArray.from(atob(m.data), x => x.charCodeAt(0)), m.width, m.height), 0, 0);
      picture.appendChild(c);
      for (const i of card.issues) {
        // A little around the element, so that the frame does not cover it; what sticks out is marked at the edge.
        const left = Math.max(1, Math.min(w - 7, i.x * s - 2)), top = Math.max(1, Math.min(h - 7, i.y * s - 2));
        const mark = make('div', i.warning ? 'mark warning' : 'mark');
        mark.dataset.key = issueKey(i);
        mark.style.left = left + 'px'; mark.style.top = top + 'px';
        mark.style.width = Math.max(6, Math.min(w - 1, (i.x + i.width) * s + 2) - left) + 'px';
        mark.style.height = Math.max(6, Math.min(h - 1, (i.y + i.height) * s + 2) - top) + 'px';
        picture.appendChild(mark);
      }
      caption.append(make('small', '', Math.round(m.viewWidth) + '\u00d7' + Math.round(m.viewHeight)));
      const warnings = card.issues.filter(i => i.warning).length;
      if (warnings) caption.append(make('em', '', String(warnings)));
    }
    card.element.append(picture, caption);
    if (cards.every(c => !c.pending)) showFindings();
    summarize();
  }
  function merged() {
    const all = new Map();
    for (const c of cards) for (const i of c.issues) {
      const key = issueKey(i);
      if (!all.has(key)) all.set(key, { key, issue: i, names: new Set() });
      all.get(key).names.add(c.name);
    }
    return [...all.values()].sort((a, b) => Number(b.issue.warning) - Number(a.issue.warning) || (a.issue.line ?? 0) - (b.issue.line ?? 0));
  }
  function highlight(key) {
    $('cards').classList.toggle('focus', !!key);
    for (const mark of document.querySelectorAll('.mark')) mark.classList.toggle('on', mark.dataset.key === key);
  }
  // Every problem once, with the number of variants it occurs in. Pointing at one marks it in the pictures.
  function showFindings() {
    $('findings').textContent = '';
    highlight(undefined);
    for (const { key, issue, names } of merged()) {
      const row = make('button', issue.warning ? 'finding warning' : 'finding'), list = [...names];
      row.title = issue.code + ': ' + issue.message + '\\n' + list.join('\\n');
      row.append(make('span', '', issue.message),
        make('small', '', list.length === cards.length ? 'all variants' : list.length === 1 ? list[0] : list.length + ' of ' + cards.length));
      row.onmouseenter = row.onfocus = () => highlight(key);
      row.onmouseleave = row.onblur = () => highlight(undefined);
      if (issue.line !== undefined) row.onclick = () => vscode.postMessage({ type: 'goto', line: issue.line, character: issue.character });
      $('findings').appendChild(row);
    }
  }
  function summarize() {
    const pending = cards.filter(c => c.pending).length;
    if (pending) {
      $('variantSummary').textContent = 'Updating\u2026 ' + (cards.length - pending) + ' of ' + cards.length;
      return;
    }
    const count = (n, what) => n + ' ' + what + (n === 1 ? '' : 's');
    const found = merged(), warnings = found.filter(f => f.issue.warning).length, failed = cards.filter(c => c.failed).length;
    const parts = [count(cards.length, 'variant')];
    if (failed) parts.push(failed + ' not shown');
    if (warnings) parts.push(count(warnings, 'problem'));
    if (found.length > warnings) parts.push(count(found.length - warnings, 'hint'));
    if (parts.length === 1) parts.push('no problems');
    $('variantSummary').textContent = parts.join('  \u00b7  ');
  }

  $('zoom').onchange = () => setZoom($('zoom').value === 'fit' ? 'fit' : Number($('zoom').value));
  $('theme').onchange = sendOptions;
  $('size').onchange = () => setSize(Number($('size').value), rotated);
  $('rotate').onclick = () => setSize(Number($('size').value), !rotated);
  $('host').onchange = () => vscode.postMessage({ type: 'host', path: $('host').value });
  $('restart').onclick = () => vscode.postMessage({ type: 'restart' });
  $('build').onclick = () => vscode.postMessage({ type: 'build' });
  $('log').onclick = () => vscode.postMessage({ type: 'log' });
  new ResizeObserver(updateFit).observe(surface);

  // ---- input: CSS pixels on the canvas -> Avalonia units
  function point(e) {
    const r = canvas.getBoundingClientRect();
    return { x: (e.clientX - r.left) / zoom, y: (e.clientY - r.top) / zoom };
  }
  function modifiers(e) {
    const m = [];
    // Select: Alt is what passes a click on to the application, the application gets a plain click.
    if (e.altKey && mode === 'interact') m.push('Alt'); if (e.ctrlKey) m.push('Control'); if (e.shiftKey) m.push('Shift'); if (e.metaKey) m.push('Windows');
    if (e.buttons & 1) m.push('LeftMouseButton'); if (e.buttons & 2) m.push('RightMouseButton'); if (e.buttons & 4) m.push('MiddleMouseButton');
    return m;
  }
  const buttons = ['Left', 'Middle', 'Right'];
  let lastMove = 0, armed = false, placing = false;
  const notForwarded = new Set();   // buttons whose press did not go to the application: their release does not either

  // ---- what a click does: 'select' (the element and its markup; Alt+Click clicks the application) or 'interact'
  // (the application gets it; Ctrl+Click selects). The same table as PreviewClickRouting.Route (src/XamlPane.Previewer).
  let mode = '${click}';
  let names = true;                 // the outlines show the element's name
  function route(left, ctrl, alt) {
    if (mode === 'interact') return left && ctrl ? 'select' : 'forward';
    if (alt) return 'forward';
    return left ? 'select' : 'ignore';
  }
  function showMode() {
    const b = $('mode');
    b.textContent = mode === 'select' ? 'Select' : 'Interact';
    b.title = mode === 'select'
      ? 'Select: a click selects the element and its markup; drag the selected element to move it, a handle to resize it. The application does not get the click (Alt+Click: click the application). Click to switch to Interact.'
      : 'Interact: a click goes to the application (Ctrl+Click selects the element). Click to switch to Select.';
  }
  $('mode').onclick = () => { mode = mode === 'select' ? 'interact' : 'select'; showMode(); };
  showMode();
  // A name longer than its element is cut off, and it goes inside the corner when there is no room above.
  function label(span, text, r, above) {
    span.textContent = text;
    span.style.maxWidth = Math.max(80, r.width * zoom) + 'px';
    if (r.y * zoom < above) span.style.top = '0';
    else span.style.removeProperty('top');
    span.style.display = names && text ? '' : 'none';
  }

  // ---- the element at the editor's caret
  let source = { rects: [], label: '' };
  function showSource(reveal) {
    const layer = $('source');
    layer.textContent = '';
    source.rects.forEach((r, i) => {
      // The selection frame is around the same element: it says it all (and has the name).
      if (selection && Math.abs(selection.x - r.x) + Math.abs(selection.y - r.y) + Math.abs(selection.width - r.width) + Math.abs(selection.height - r.height) < 1) return;
      const d = document.createElement('div');
      d.style.left = (r.x * zoom) + 'px'; d.style.top = (r.y * zoom) + 'px';
      d.style.width = Math.max(2, r.width * zoom) + 'px'; d.style.height = Math.max(2, r.height * zoom) + 'px';
      if (i === 0 && source.label) {
        const s = document.createElement('span');
        label(s, source.label + (source.rects.length > 1 ? ' \u00d7' + source.rects.length : ''), r, 15);
        d.appendChild(s);
      }
      layer.appendChild(d);
      if (i === 0 && reveal) { anchor = null; d.scrollIntoView({ block: 'nearest', inline: 'nearest' }); }
    });
  }

  // ---- the selected element: move it by dragging its frame, resize it by dragging a handle
  let selection = null;   // { x, y, width, height (Avalonia units), label, line, character }
  let drag = null;        // { mode: 'move' | 'e' | 's' | 'se', startX, startY (client), moved }
  const box = $('highlight'), ghost = $('ghost');
  function place(element, r) {
    element.style.left = (r.x * zoom) + 'px'; element.style.top = (r.y * zoom) + 'px';
    element.style.width = Math.max(2, r.width * zoom) + 'px'; element.style.height = Math.max(2, r.height * zoom) + 'px';
  }
  function showSelection() {
    ghost.style.display = 'none';
    showSource(false);
    if (!selection) { box.style.display = 'none'; return; }
    place(box, selection);
    label(box.firstElementChild, selection.label, selection, 18);
    box.style.display = 'block';
  }
  function dragged(e, drag) {
    const dx = (e.clientX - drag.startX) / zoom, dy = (e.clientY - drag.startY) / zoom;
    if (drag.mode === 'move') return { x: selection.x + dx, y: selection.y + dy, width: selection.width, height: selection.height, dx, dy };
    return {
      x: selection.x, y: selection.y, dx, dy,
      width: drag.mode === 's' ? selection.width : Math.max(1, selection.width + dx),
      height: drag.mode === 'e' ? selection.height : Math.max(1, selection.height + dy),
    };
  }
  box.addEventListener('mousedown', e => {
    if (e.button !== 0 || !selection) return;
    if (armed) { const p = point(e); disarm(false); vscode.postMessage({ type: 'place', x: p.x, y: p.y }); e.preventDefault(); return; }
    const click = route(true, e.ctrlKey || e.metaKey, e.altKey);
    if (click === 'select' && mode === 'interact') {
      // Ctrl+Click selects what is under the mouse, also inside the current selection.
      const p = point(e);
      vscode.postMessage({ type: 'pick', x: p.x, y: p.y });
      e.preventDefault();
      return;
    }
    const handle = e.target.tagName === 'I' ? e.target.className : 'move';
    drag = { mode: handle, startX: e.clientX, startY: e.clientY, moved: false, click };
    e.preventDefault();
  });
  window.addEventListener('mousemove', e => {
    if (!drag || !selection) return;
    if (!drag.moved && Math.abs(e.clientX - drag.startX) + Math.abs(e.clientY - drag.startY) < 4) return;
    drag.moved = true;
    place(ghost, dragged(e, drag));
    ghost.style.display = 'block';
  });
  window.addEventListener('mouseup', e => {
    if (!drag || !selection) return;
    const current = drag;
    drag = null;
    ghost.style.display = 'none';
    if (!current.moved) {
      if (current.mode !== 'move') return;
      const p = point(e);
      if (current.click === 'select') {
        // Select: a click inside the selected element selects what is under the mouse (one of its children).
        vscode.postMessage({ type: 'pick', x: p.x, y: p.y, keepFocus: true });
        return;
      }
      // The click goes to the application, as if the frame were not there.
      input('down', e, { button: 'Left' }); input('up', e, { button: 'Left' });
      if (mode === 'interact') vscode.postMessage({ type: 'click', x: p.x, y: p.y });
      return;
    }
    const r = dragged(e, current);
    const target = { line: selection.line, character: selection.character };
    box.style.display = 'none';
    if (current.mode === 'move') {
      const drop = point(e);
      vscode.postMessage(Object.assign({ type: 'move', dx: r.dx, dy: r.dy, dropX: drop.x, dropY: drop.y, expectX: r.x + r.width / 2, expectY: r.y + r.height / 2 }, target));
    } else {
      vscode.postMessage(Object.assign({
        type: 'resize', expectX: r.x + Math.min(r.width, 8) / 2, expectY: r.y + Math.min(r.height, 8) / 2,
        width: current.mode === 's' ? undefined : r.width, height: current.mode === 'e' ? undefined : r.height,
      }, target));
    }
  });
  function disarm(tell) {
    if (!armed) return;
    armed = false;
    document.body.classList.remove('armed');
    $('notice').textContent = '';
    if (tell) vscode.postMessage({ type: 'disarm' });
  }
  window.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    disarm(true);
    if (drag) { drag = null; showSelection(); } else if (selection) { selection = null; showSelection(); }
  });
  function input(kind, e, extra) {
    vscode.postMessage({ type: 'input', event: Object.assign({ kind, modifiers: modifiers(e) }, point(e), extra || {}) });
  }
  canvas.addEventListener('mousemove', e => {
    // The pointer cursor: the modifier that makes a click do the other thing is down.
    document.body.classList.toggle('ctrl', mode === 'interact' ? e.ctrlKey || e.metaKey : e.altKey);
    const now = Date.now();
    if (now - lastMove < 30) return;   // don't flood the server
    lastMove = now;
    input('move', e);
  });
  canvas.addEventListener('mousedown', e => {
    if (armed && e.button === 0) {
      // A control from the toolbox is waiting: this click says where it goes (the application does not see it).
      const p = point(e);
      disarm(false);
      placing = true;
      vscode.postMessage({ type: 'place', x: p.x, y: p.y });
      e.preventDefault();
      return;
    }
    const action = route(e.button === 0, e.ctrlKey || e.metaKey, e.altKey);
    if (action !== 'forward') {
      // Not forwarded to the application, and neither is the matching button release.
      notForwarded.add(e.button);
      if (action === 'select') {
        const p = point(e);
        vscode.postMessage({ type: 'pick', x: p.x, y: p.y, keepFocus: mode === 'select' });
      }
      e.preventDefault();
      return;
    }
    input('down', e, { button: buttons[e.button] || 'Left' });
    if (e.button === 0 && mode === 'interact') { const p = point(e); vscode.postMessage({ type: 'click', x: p.x, y: p.y }); }
  });
  canvas.addEventListener('mouseup', e => {
    if (notForwarded.delete(e.button)) return;
    if (placing && e.button === 0) { placing = false; return; }
    input('up', e, { button: buttons[e.button] || 'Left' });
  });
  surface.addEventListener('mousedown', () => anchor = null, true); // perhaps the scroll bar: the next zoom starts afresh
  // Ctrl+Wheel zooms (anywhere in the preview area); a plain wheel over the design scrolls its content.
  surface.addEventListener('wheel', e => {
    if (e.ctrlKey || e.metaKey) {
      e.preventDefault();
      const next = Math.max(0.1, Math.min(8, Math.round(zoom * (e.deltaY < 0 ? 1.1 : 1 / 1.1) * 100) / 100));
      if (next !== zoom) setZoom(next, { x: e.clientX, y: e.clientY });
      return;
    }
    if (e.target !== canvas) return;
    input('wheel', e, { deltaX: -e.deltaX / 100, deltaY: -e.deltaY / 100 });
    e.preventDefault();
  }, { passive: false });
  canvas.addEventListener('contextmenu', e => e.preventDefault());

  vscode.postMessage({ type: 'ready', devicePixelRatio: window.devicePixelRatio, zoom });
})();
</script>
</body>
</html>`;
}
