using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Settings dialog body (VS Code-like): a search box that filters settings, a clipped scrolling body of titled
    /// sections (every label wraps instead of being cut off) and a fixed footer with Save / Cancel. The modal host
    /// gives the view a bounded height, so nothing draws outside the dialog frame.
    /// </summary>
    public static class SettingsDialogView
    {
        public const string RootName = "SettingsView";
        public const string ScrollName = "SettingsScroll";
        public const string SearchName = "SettingsSearch";
        public const string NoResultsName = "SettingsNoResults";
        public const string SaveName = "SettingsSaveBtn";
        public const string CancelName = "SettingsCancelBtn";
        /// <summary>Check box rows are 24 px (Fluent's 32 px made the list look sparse); rows are 8 px apart.</summary>
        public const double RowMinHeight = 24;

        /// <summary>One filterable setting row.</summary>
        private sealed class Entry
        {
            public Control Row;
            public string Haystack;
            public Section Section;
            /// <summary>Extra visibility rule (e.g. rows that only apply to the selected provider).</summary>
            public Func<bool> Condition;
        }

        private sealed class Section
        {
            public StackPanel Panel;
            public readonly List<Entry> Entries = new List<Entry>();
            public readonly List<FlowGrid> Grids = new List<FlowGrid>();
        }

        /// <summary>Two-column grid of check boxes that re-packs its visible items when the filter hides some.</summary>
        private sealed class FlowGrid : Grid
        {
            public readonly List<Control> Items = new List<Control>();

            public FlowGrid()
            {
                ColumnDefinitions = new ColumnDefinitions("*,*");
                Margin = new Thickness(0, 0, 0, -8); // the last row's gap is the section's own 8 px spacing
            }

            public void Add(Control c)
            {
                Items.Add(c);
                Children.Add(c);
                Relayout();
            }

            public void Relayout()
            {
                RowDefinitions.Clear();
                int n = 0;
                foreach (var c in Items)
                {
                    if (!c.IsVisible) continue;
                    int row = n / 2, col = n % 2;
                    if (col == 0) RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    Grid.SetRow(c, row);
                    Grid.SetColumn(c, col);
                    c.Margin = new Thickness(col == 0 ? 0 : 8, 0, col == 0 ? 8 : 0, 8);
                    n++;
                }
                IsVisible = n > 0;
            }
        }

        public const string ApiKeyRowName = "SettingsApiKeyRow";
        public const string ModelRowName = "SettingsModelRow";
        public const string RymiqAccountRowName = "SettingsRymiqAccountRow";
        public const string RymiqTierComboName = "SettingsRymiqTierCombo";
        public const string ProviderComboName = "SettingsProviderCombo";
        public const string InlineSuggestCheckName = "SettingsInlineSuggestChk";
        public const string AutocompleteModelBoxName = "SettingsAutocompleteModelBox";
        public const string InlineDebounceBoxName = "SettingsInlineDebounceBox";
        public const string InlineExcludeBoxName = "SettingsInlineExcludeBox";

        public static Control Build(StudioSettings settings, StudioTheme theme, Action<StudioSettings> onApplied, Action onClosed, Control workspaceTrustSection = null, RymiqSettingsHooks rymiq = null)
        {
            var fg = AvaloniaColorHelper.ToBrush(theme.TextPrimary);
            var fg2 = AvaloniaColorHelper.ToBrush(theme.TextSecondary);
            var sections = new List<Section>();
            var body = new StackPanel { Spacing = 0, Margin = new Thickness(0, 0, 14, 4) };
            Section current = null;

            void BeginSection(string title)
            {
                current = new Section { Panel = new StackPanel { Spacing = 8 } };
                var label = WorkbenchStyles.SectionLabel(title, theme);
                label.Margin = new Thickness(0, sections.Count == 0 ? 2 : 18, 0, 2);
                current.Panel.Children.Add(label);
                body.Children.Add(current.Panel);
                sections.Add(current);
            }

            Entry Register(Control row, string text, string tip)
            {
                var e = new Entry { Row = row, Section = current, Haystack = ((text ?? "") + " " + (tip ?? "")).ToLowerInvariant() };
                current.Entries.Add(e);
                return e;
            }

            Entry AddRow(Control row, string text, string tip)
            {
                current.Panel.Children.Add(row);
                return Register(row, text, tip);
            }

            TextBlock Wrapping(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = UiTokens.FontUi, VerticalAlignment = VerticalAlignment.Center };

            CheckBox Check(string text, bool value, string tip)
            {
                var c = new CheckBox { Content = Wrapping(text), IsChecked = value, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = RowMinHeight };
                if (!string.IsNullOrEmpty(tip)) ToolTip.SetTip(c, tip);
                return c;
            }

            CheckBox AddCheck(string text, bool value, string tip)
            {
                var c = Check(text, value, tip);
                AddRow(c, text, tip);
                return c;
            }

            FlowGrid AddGrid()
            {
                var g = new FlowGrid();
                current.Panel.Children.Add(g);
                current.Grids.Add(g);
                return g;
            }

            void AddToGrid(FlowGrid g, CheckBox c, string text)
            {
                g.Add(c);
                Register(c, text, ToolTip.GetTip(c) as string);
            }

            /// <summary>Label (wrapping, fixed column) + control; stacks the control under the label when narrow.</summary>
            Entry AddLabeled(string label, Control control, string tip, string extraKeywords = null)
            {
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("170,*") };
                var l = Wrapping(label);
                l.Foreground = fg2;
                l.Margin = new Thickness(0, 0, 12, 0);
                g.Children.Add(l);
                Grid.SetColumn(control, 1);
                control.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(control);
                if (!string.IsNullOrEmpty(tip)) { ToolTip.SetTip(control, tip); ToolTip.SetTip(l, tip); }
                return AddRow(g, label + " " + (extraKeywords ?? ""), tip);
            }

            // ---------------------------------------------------------------- Appearance
            var themes = StudioTheme.GetAllBuiltInThemes();
            var themeCombo = new ComboBox
            {
                ItemsSource = themes.Select(t => t.Name).ToList(),
                SelectedIndex = Math.Max(0, themes.FindIndex(t => string.Equals(t.Id, settings.ThemeId, StringComparison.OrdinalIgnoreCase))),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var minimapChk = Check("Show editor minimap", settings.ShowMinimap, "editor.minimap.enabled");
            var restoreModes = new[] { "all", "one", "none" };
            var restoreCombo = new ComboBox
            {
                ItemsSource = restoreModes,
                SelectedIndex = Math.Max(0, Array.IndexOf(restoreModes, settings.WindowRestoreWindows ?? "all")),
                HorizontalAlignment = HorizontalAlignment.Left,
                MinWidth = 150
            };
            BeginSection("Appearance");
            AddLabeled("Color Theme", themeCombo, "workbench.colorTheme", string.Join(" ", themes.Select(t => t.Name)));
            AddRow(minimapChk, "Show editor minimap", "editor.minimap.enabled");
            AddLabeled("Restore Windows", restoreCombo, "window.restoreWindows", "restore windows all one none");

            // ---------------------------------------------------------------- Editor
            var fontBox = new TextBox { Text = settings.FontSize.ToString("0.#", CultureInfo.InvariantCulture), Width = 90, HorizontalAlignment = HorizontalAlignment.Left };
            var tabBox = new TextBox { Text = settings.TabSize.ToString(CultureInfo.InvariantCulture), Width = 90, HorizontalAlignment = HorizontalAlignment.Left };
            BeginSection("Editor");
            AddLabeled("Font Size", fontBox, "editor.fontSize");
            AddLabeled("Tab Size", tabBox, "editor.tabSize");
            var wrapChk = AddCheck(AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform("Word wrap (Alt+Z)"), settings.WordWrap, "editor.wordWrap");
            var insertSpacesChk = AddCheck("Insert spaces when pressing Tab", settings.InsertSpaces, "editor.insertSpaces");
            var detectIndentChk = AddCheck("Detect indentation from the file's content and .editorconfig", settings.DetectIndentation, "editor.detectIndentation");
            var niceties = EditorNicetiesSettingsPanel.Build(settings, theme, AvaloniaColorHelper.ToAvColor(theme.TextPrimary));
            var smoothness = EditorSmoothnessSettingsPanel.Build(settings, AvaloniaColorHelper.ToAvColor(theme.TextPrimary));
            var nicetyGrid = AddGrid();
            foreach (var box in niceties.Boxes.Concat(smoothness.Boxes))
            {
                string text = box.Content as string ?? "";
                box.Content = Wrapping(text);
                box.HorizontalAlignment = HorizontalAlignment.Stretch;
                box.MinHeight = RowMinHeight;
                AddToGrid(nicetyGrid, box, text);
            }
            AddLabeled("Cursor Blinking", smoothness.BlinkCombo, "editor.cursorBlinking", "caret cursor blink smooth phase expand solid");
            AddLabeled("Mouse Wheel Scroll Sensitivity", smoothness.SensitivityBox, "editor.mouseWheelScrollSensitivity", "scroll wheel trackpad speed");
            AddLabeled("Fast Scroll Sensitivity (Alt)", smoothness.FastSensitivityBox, "editor.fastScrollSensitivity", "scroll wheel option alt speed");

            // ---------------------------------------------------------------- Files
            BeginSection("Files");
            var parity = ParitySettingsSection.CreateControls(settings);
            var autoSaveRow = new WrapPanel { Orientation = Orientation.Horizontal };
            parity.ModeCombo.Margin = new Thickness(0, 0, 12, 4);
            autoSaveRow.Children.Add(parity.ModeCombo);
            var delayLabel = new TextBlock { Text = "Delay (ms)", Foreground = fg2, FontSize = UiTokens.FontUi, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) };
            autoSaveRow.Children.Add(delayLabel);
            parity.DelayBox.Margin = new Thickness(0, 0, 0, 4);
            autoSaveRow.Children.Add(parity.DelayBox);
            AddLabeled("Auto Save", autoSaveRow, "files.autoSave / files.autoSaveDelay", "delay");
            var saveGrid = AddGrid();
            foreach (var pair in parity.SaveChecks) AddToGrid(saveGrid, Restyle(pair.Item1, fg), pair.Item2);
            var excludedBox = new TextBox { Text = settings.ExcludedFolders ?? "", TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Stretch };
            AddLabeled("Excluded folders (comma-separated)", excludedBox, "files.exclude", "exclude workspace");

            // ---------------------------------------------------------------- Source control
            BeginSection("Source Control");
            var fetchRow = new WrapPanel { Orientation = Orientation.Horizontal };
            Restyle(parity.AutoFetch, fg).Margin = new Thickness(0, 0, 12, 4);
            fetchRow.Children.Add(parity.AutoFetch);
            fetchRow.Children.Add(new TextBlock { Text = "every (seconds)", Foreground = fg2, FontSize = UiTokens.FontUi, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) });
            parity.Period.Margin = new Thickness(0, 0, 0, 4);
            fetchRow.Children.Add(parity.Period);
            AddRow(fetchRow, "Auto fetch every seconds git", "git.autofetch git.autofetchPeriod");
            AddRow(Restyle(parity.Rebase, fg), "Rebase when syncing git", "git.rebaseWhenSync");

            // ---------------------------------------------------------------- Terminal, network
            BeginSection("Terminal");
            var venvChk = AddCheck("Activate the Python environment in new terminals", settings.ActivatePythonEnvironmentInTerminal, "python.terminal.activateEnvironment");
            var termFeel = TerminalFeelSettingsPanel.Build(settings, AvaloniaColorHelper.ToAvColor(theme.TextPrimary));
            var termGrid = AddGrid();
            AddToGrid(termGrid, termFeel.BlinkBox, "Terminal cursor blinking");
            AddToGrid(termGrid, termFeel.SmoothBox, "Terminal smooth scrolling");
            AddLabeled("Cursor Style", termFeel.StyleCombo, "terminal.integrated.cursorStyle", "terminal cursor block line bar underline");
            AddLabeled("Cursor Style (Unfocused)", termFeel.InactiveCombo, "terminal.integrated.cursorStyleInactive", "terminal cursor outline inactive");
            AddLabeled("Font Size", termFeel.FontSizeBox, "terminal.integrated.fontSize", "terminal font size");
            AddLabeled("Line Height", termFeel.LineHeightBox, "terminal.integrated.lineHeight", "terminal line height spacing");
            AddLabeled("Font Family", termFeel.FontFamilyBox, "terminal.integrated.fontFamily", "terminal font family");
            AddLabeled("Minimum Contrast Ratio", termFeel.ContrastBox, "terminal.integrated.minimumContrastRatio", "terminal contrast colors");
            BeginSection("Language Servers");
            var lspAutoInstallChk = AddCheck("Install missing language servers automatically (into codeLess's own folder; never global, never sudo)", settings.AutoInstallLanguageServers, "codeless.languageServers.autoInstall");
            BeginSection("Network & Updates");
            var offlineChk = AddCheck("Offline mode: block all non-local network requests (local Ollama / LM Studio keep working)", NetworkLedger.OfflineMode, "codeless.offlineMode");
            var updateModeCombo = new ComboBox
            {
                ItemsSource = UpdateModes.All.Select(UpdateModes.Label).ToList(),
                SelectedIndex = Math.Max(0, Array.IndexOf(UpdateModes.All, settings.GetEffectiveUpdateMode())),
                HorizontalAlignment = HorizontalAlignment.Left,
                MinWidth = 300
            };
            AddLabeled("Update mode", updateModeCombo, "update.mode", "check for updates automatically download restart none manual start default");

            // ---------------------------------------------------------------- Workspace Trust (changes apply immediately)
            if (workspaceTrustSection != null)
            {
                BeginSection("Workspace Trust");
                AddRow(workspaceTrustSection, "Workspace trust trusted folders restricted mode security", "security.workspace.trust");
            }

            // ---------------------------------------------------------------- AI
            var providers = LlmHarnessAndAgentEngine.GetAllProviderTemplates();
            string activeNormId = StudioSettings.NormalizeProviderId(settings.ActiveProvider);
            int initProvIdx = providers.FindIndex(p =>
                string.Equals(p.Name, settings.ActiveProvider, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(StudioSettings.NormalizeProviderId(p.Name), activeNormId, StringComparison.OrdinalIgnoreCase));
            var providerCombo = new ComboBox { Name = ProviderComboName, ItemsSource = providers.Select(p => p.Name).ToList(), SelectedIndex = Math.Max(0, initProvIdx), HorizontalAlignment = HorizontalAlignment.Stretch };
            bool RymiqSelected() => providerCombo.SelectedIndex >= 0 && providerCombo.SelectedIndex < providers.Count &&
                string.Equals(StudioSettings.NormalizeProviderId(providers[providerCombo.SelectedIndex].Name), RymiqEndpoints.VendorId, StringComparison.OrdinalIgnoreCase);
            Action refilter = null;
            var modelBox = new TextBox { Text = settings.ActiveModel ?? "", HorizontalAlignment = HorizontalAlignment.Stretch };
            var apiKeyBox = new TextBox { Text = settings.GetActiveApiKey() ?? "", PasswordChar = '•', Watermark = "sk-... (stored per provider)", HorizontalAlignment = HorizontalAlignment.Stretch };
            providerCombo.SelectionChanged += (s, e) =>
            {
                if (providerCombo.SelectedIndex >= 0 && providerCombo.SelectedIndex < providers.Count)
                {
                    var selectedProv = providers[providerCombo.SelectedIndex];
                    apiKeyBox.Text = settings.GetApiKeyForProvider(selectedProv.Name) ?? "";
                    if (!string.IsNullOrWhiteSpace(selectedProv.DefaultModel) && !RymiqModels.IsTier(selectedProv.DefaultModel)) modelBox.Text = selectedProv.DefaultModel;
                }
                refilter?.Invoke();
            };
            BeginSection("AI Provider & BYOK");
            AddLabeled("Provider", providerCombo, "codeless.ai.provider", "ai byok llm " + string.Join(" ", providers.Select(p => p.Name)));
            var modelEntry = AddLabeled("Model", modelBox, "codeless.ai.model", "ai byok llm");
            modelEntry.Row.Name = ModelRowName;
            modelEntry.Condition = () => !RymiqSelected();
            var keyEntry = AddLabeled("API key", apiKeyBox, "Stored per provider in your settings file", "ai byok llm secret token");
            keyEntry.Row.Name = ApiKeyRowName;
            keyEntry.Condition = () => !RymiqSelected(); // Rymiq AI signs in with a browser: no key, no base URL

            // Rymiq AI: account (sign in / out; the code shows inline) and tier (server labels).
            var rymiqStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = UiTokens.FontUi, VerticalAlignment = VerticalAlignment.Center, Foreground = fg };
            var rymiqBtn = new Button { Name = "SettingsRymiqSignInBtn", Padding = new Thickness(10, 3), MinHeight = UiTokens.ControlHeight, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var rymiqCancel = new Button { Content = "Cancel", Padding = new Thickness(10, 3), MinHeight = UiTokens.ControlHeight, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            WorkbenchStyles.StyleSecondaryButton(rymiqCancel, theme);
            var rymiqAccountPanel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            rymiqAccountPanel.Children.Add(rymiqStatus);
            Grid.SetColumn(rymiqBtn, 1); rymiqAccountPanel.Children.Add(rymiqBtn);
            Grid.SetColumn(rymiqCancel, 2); rymiqAccountPanel.Children.Add(rymiqCancel);
            var tierCombo = new ComboBox { Name = RymiqTierComboName, HorizontalAlignment = HorizontalAlignment.Stretch };
            bool rymiqSignedIn = false;
            void RefreshRymiqRows()
            {
                var acct = rymiq?.Account;
                var snap = acct?.GetSnapshot();
                rymiqSignedIn = snap != null && snap.IsSignedIn;
                rymiqCancel.IsVisible = false;
                if (snap == null) { rymiqStatus.Text = "Not available"; rymiqBtn.IsVisible = false; }
                else if (snap.IsSignedIn)
                {
                    string plan = string.IsNullOrEmpty(snap.PlanLabel) ? "" : " · " + snap.PlanLabel;
                    rymiqStatus.Text = "Signed in as " + RymiqAccountView.AccountTitle(snap) + plan;
                    rymiqBtn.Content = "Sign out";
                    rymiqBtn.IsVisible = true;
                    WorkbenchStyles.StyleSecondaryButton(rymiqBtn, theme);
                }
                else if (snap.State == RymiqAccountState.SigningIn)
                {
                    var p = acct.PendingSignInPrompt;
                    rymiqStatus.Text = p == null || string.IsNullOrEmpty(p.UserCode) ? "Starting sign-in…" : RymiqAccountView.EnterCodeText(p.UserCode);
                    rymiqBtn.IsVisible = false;
                    rymiqCancel.IsVisible = true;
                }
                else
                {
                    rymiqStatus.Text = string.IsNullOrEmpty(snap.Message) ? "Not signed in" : snap.Message;
                    rymiqBtn.Content = RymiqAccountView.SignInButtonText;
                    rymiqBtn.IsVisible = true;
                    WorkbenchStyles.StylePrimaryButton(rymiqBtn, theme);
                }
                var choices = acct == null ? new List<RymiqTierChoice>() : RymiqAccountView.TierChoices(acct);
                string keep = (tierCombo.SelectedItem as RymiqTierChoice)?.Id ?? rymiq?.CurrentTier ?? RymiqAccountView.CurrentTier(settings, settings.ActiveModel);
                tierCombo.ItemsSource = choices;
                int ti = RymiqAccountView.IndexOfTier(choices, keep);
                tierCombo.SelectedIndex = ti >= 0 ? ti : Math.Max(0, RymiqAccountView.IndexOfTier(choices, RymiqModels.Balanced));
            }
            rymiqBtn.Click += (s, e) => { if (rymiqSignedIn) rymiq?.SignOut?.Invoke(); else rymiq?.SignIn?.Invoke(); RefreshRymiqRows(); };
            rymiqCancel.Click += (s, e) => { rymiq?.CancelSignIn?.Invoke(); RefreshRymiqRows(); };
            if (rymiq != null)
            {
                Action onChanged = () => RefreshRymiqRows();
                rymiq.Changed += onChanged;
                rymiqAccountPanel.DetachedFromVisualTree += (s, e) => rymiq.Changed -= onChanged;
            }
            RefreshRymiqRows();
            var rymiqAccountEntry = AddLabeled("Rymiq AI account", rymiqAccountPanel, "Sign in with your browser; no API key needed", "rymiq ai account sign in sign out hosted");
            rymiqAccountEntry.Row.Name = RymiqAccountRowName;
            rymiqAccountEntry.Condition = RymiqSelected;
            var tierEntry = AddLabeled("Model tier", tierCombo, "codeless.ai.model (Rymiq AI tiers; labels and availability come from your plan)", "rymiq ai model tier economy balanced thinking");
            tierEntry.Condition = RymiqSelected;
            var nativeToolsChk = AddCheck("Use native tool calling when supported by the provider", settings.NativeToolCalling, "codeless.agent.nativeToolCalling");

            // ---------------------------------------------------------------- Autocomplete (inline suggestions)
            BeginSection("Autocomplete");
            var ghostChk = AddCheck("Show inline suggestions (ghost text) while typing — Tab accepts, Esc dismisses", settings.EnableInlineGhostText, "editor.inlineSuggest.enabled");
            ghostChk.Name = InlineSuggestCheckName;
            var autocompleteModelBox = new TextBox { Name = AutocompleteModelBoxName, Text = settings.AutocompleteModel ?? "", Watermark = "Empty = Rymiq AI when signed in, else provider default", HorizontalAlignment = HorizontalAlignment.Stretch };
            AddLabeled("Autocomplete model", autocompleteModelBox, "Signed in to Rymiq AI, suggestions come from Rymiq AI whatever the chat provider. Set a model here to use your own key instead (empty = Rymiq AI, or the provider's default).", "autocomplete inline suggestion ghost text model fim");
            var debounceBox = new TextBox { Name = InlineDebounceBoxName, Text = settings.InlineCompletionDebounceMs.ToString(CultureInfo.InvariantCulture), Watermark = "0 = automatic", HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 120 };
            AddLabeled("Suggestion delay (ms)", debounceBox, "Wait after typing before asking for a suggestion (0 = automatic, 0–5000)", "autocomplete inline suggestion debounce delay");
            var excludeBox = new TextBox { Name = InlineExcludeBoxName, Text = settings.InlineCompletionExcludePatterns ?? "", Watermark = "e.g. *.secret, config/prod/**", HorizontalAlignment = HorizontalAlignment.Stretch };
            AddLabeled("Excluded files", excludeBox, "Files never sent for inline suggestions (comma- or semicolon-separated globs). Secret files such as .env, *.pem, *.key and SSH keys are always excluded.", "autocomplete inline suggestion exclude excluded files secrets glob");

            // ---------------------------------------------------------------- search + chrome
            var noResults = new TextBlock
            {
                Name = NoResultsName,
                Text = "No settings found.",
                FontSize = UiTokens.FontUi,
                Foreground = fg2,
                Margin = new Thickness(0, 12, 0, 0),
                IsVisible = false
            };
            body.Children.Add(noResults);

            var scroll = new ScrollViewer
            {
                Name = ScrollName,
                Content = body,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var search = new TextBox { Name = SearchName, Watermark = "Search settings", FontSize = UiTokens.FontUi, Margin = new Thickness(0, 0, 0, 0) };
            var countText = new TextBlock { FontSize = UiTokens.FontSmall, Foreground = fg2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 10) };
            searchRow.Children.Add(search);
            Grid.SetColumn(countText, 1);
            searchRow.Children.Add(countText);

            void ApplyFilter()
            {
                string q = (search.Text ?? "").Trim().ToLowerInvariant();
                string[] terms = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int shown = 0, total = 0;
                foreach (var sec in sections)
                {
                    int secShown = 0;
                    foreach (var e in sec.Entries)
                    {
                        total++;
                        bool match = terms.All(t => e.Haystack.Contains(t)) && (e.Condition == null || e.Condition());
                        e.Row.IsVisible = match;
                        if (match) { secShown++; shown++; }
                    }
                    foreach (var g in sec.Grids) g.Relayout();
                    sec.Panel.IsVisible = secShown > 0;
                }
                noResults.IsVisible = shown == 0;
                countText.Text = terms.Length == 0 ? "" : (shown == 1 ? "1 setting found" : shown.ToString(CultureInfo.InvariantCulture) + " settings found");
                scroll.Offset = new Vector(0, 0);
            }
            search.TextChanged += (s, e) => ApplyFilter();
            refilter = ApplyFilter;
            ApplyFilter(); // provider-specific rows (API key vs Rymiq AI account)

            var saveBtn = new Button { Name = SaveName, Content = "Save & Apply", Padding = new Thickness(14, 4), MinHeight = UiTokens.ControlHeight, VerticalContentAlignment = VerticalAlignment.Center };
            WorkbenchStyles.StylePrimaryButton(saveBtn, theme);
            var closeBtn = new Button { Name = CancelName, Content = "Cancel", Padding = new Thickness(14, 4), MinHeight = UiTokens.ControlHeight, VerticalContentAlignment = VerticalAlignment.Center };
            WorkbenchStyles.StyleSecondaryButton(closeBtn, theme);
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            footer.Children.Add(saveBtn);
            footer.Children.Add(closeBtn);
            var footerBorder = new Border
            {
                Child = footer,
                BorderThickness = new Thickness(0, 1, 0, 0),
                BorderBrush = AvaloniaColorHelper.ToBrush(theme.BorderSubtle),
                Padding = new Thickness(0, 12, 0, 0),
                Margin = new Thickness(0, 8, 0, 0)
            };

            saveBtn.Click += (s, e) =>
            {
                if (themeCombo.SelectedIndex >= 0 && themeCombo.SelectedIndex < themes.Count)
                    settings.ThemeId = themes[themeCombo.SelectedIndex].Id;
                if (float.TryParse(fontBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float fs) && fs >= 8 && fs <= 32)
                    settings.FontSize = fs;
                if (int.TryParse(tabBox.Text, out int ts) && ts >= 1 && ts <= 16)
                    settings.TabSize = ts;
                settings.WordWrap = wrapChk.IsChecked == true;
                settings.InsertSpaces = insertSpacesChk.IsChecked == true;
                settings.DetectIndentation = detectIndentChk.IsChecked == true;
                settings.ShowMinimap = minimapChk.IsChecked == true;
                if (restoreCombo.SelectedIndex >= 0 && restoreCombo.SelectedIndex < restoreModes.Length)
                    settings.WindowRestoreWindows = restoreModes[restoreCombo.SelectedIndex];
                niceties.Apply(settings);
                smoothness.Apply(settings);
                settings.ActivatePythonEnvironmentInTerminal = venvChk.IsChecked == true;
                termFeel.Apply(settings);
                settings.AutoInstallLanguageServers = lspAutoInstallChk.IsChecked == true;
                settings.OfflineMode = offlineChk.IsChecked == true;
                if (updateModeCombo.SelectedIndex >= 0 && updateModeCombo.SelectedIndex < UpdateModes.All.Length)
                    settings.SetUpdateMode(UpdateModes.All[updateModeCombo.SelectedIndex]);
                NetworkLedger.SetOfflineMode(settings.OfflineMode);
                settings.ExcludedFolders = (excludedBox.Text ?? "").Trim();
                if (providerCombo.SelectedIndex >= 0 && providerCombo.SelectedIndex < providers.Count)
                    settings.ActiveProvider = StudioSettings.NormalizeProviderId(providers[providerCombo.SelectedIndex].Name);
                if (RymiqSelected())
                {
                    var tc = tierCombo.SelectedItem as RymiqTierChoice;
                    string tier = tc != null && tc.Available ? tc.Id : RymiqAccountView.CurrentTier(settings, settings.ActiveModel);
                    settings.ActiveModel = tier;
                    RymiqAccountView.RememberTier(settings, tier);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(modelBox.Text) && !RymiqModels.IsTier(modelBox.Text.Trim()))
                        settings.ActiveModel = modelBox.Text.Trim();
                    settings.SetApiKeyForProvider(settings.ActiveProvider, (apiKeyBox.Text ?? "").Trim());
                }
                settings.EnableInlineGhostText = ghostChk.IsChecked == true;
                settings.AutocompleteModel = (autocompleteModelBox.Text ?? "").Trim();
                settings.InlineCompletionExcludePatterns = (excludeBox.Text ?? "").Trim();
                if (int.TryParse((debounceBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dms) && dms >= 0 && dms <= 5000)
                    settings.InlineCompletionDebounceMs = dms;
                settings.NativeToolCalling = nativeToolsChk.IsChecked == true;
                parity.Apply(settings);
                onApplied?.Invoke(settings);
            };
            closeBtn.Click += (s, e) => onClosed?.Invoke();

            var root = new Grid { Name = RootName, RowDefinitions = new RowDefinitions("Auto,*,Auto") };
            root.Children.Add(searchRow);
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);
            Grid.SetRow(footerBorder, 2);
            root.Children.Add(footerBorder);
            AvaloniaModalDialogHost.SetFillsDialog(root, true);
            return root;
        }

        private static CheckBox Restyle(CheckBox c, IBrush fg)
        {
            if (c.Content is string text)
                c.Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = UiTokens.FontUi, VerticalAlignment = VerticalAlignment.Center };
            c.Foreground = fg;
            c.HorizontalAlignment = HorizontalAlignment.Stretch;
            c.VerticalContentAlignment = VerticalAlignment.Center;
            c.MinHeight = RowMinHeight;
            return c;
        }
    }

    /// <summary>What the Settings dialog needs for its Rymiq AI rows (provided by the window).</summary>
    public sealed class RymiqSettingsHooks
    {
        public RymiqAccountService Account;
        public string CurrentTier;
        public Action SignIn;
        public Action SignOut;
        public Action CancelSignIn;
        /// <summary>Raised (UI thread) when the account changed while the dialog is open.</summary>
        public event Action Changed;
        public void RaiseChanged() => Changed?.Invoke();
    }
}
