namespace RunecraftHelper
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Text;
    using ClickableTransparentOverlay.Win32;
    using GameHelper;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.Plugin.Price;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteEnums.Entity;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.States.InGameState;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json;

    public sealed partial class RunecraftHelperCore : PCore<RunecraftHelperSettings>, IDiagnosticProvider
    {
        // Backtrack across visible siblings by role, not index. A hidden sibling
        // with the same path holds the expedition bonus list, not the recipes.
        private static readonly uint[] PanelFlagFingerprints =
        {
            0x00462EF1, // window-container (its IsVisible bit toggles with the panel)
            0x00502EF3,
            0x00502EF7,
            0x00542EF1,
            0x00502EF1, // recipes-container
        };

        // Hide world overlays behind large panels, never the price labels on the panel itself.
        private static bool IsAnyLargePanelOpen =>
            Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen;

        // The scroll viewport (the fixed-size clip window) is the element matched at this fp step —
        // PanelFlagFingerprints[2] = 0x00502EF7, the recipes-container's grandparent. Live reads
        // (docs/re-findings.md §3) show it has a FIXED UnscaledSize (~770×800) while the container
        // below it is the full ~7990px-tall content that slides under it. Rows scrolled out of this
        // window keep their IsVisible bit set (the game clips them with a scissor rect, NOT the flag),
        // so the overlay must clip prices to this viewport's screen rect instead of trusting IsVisible.
        private const int ViewportStep = 2;
        private IntPtr resolvedViewport;

        // Local co-op, recomputed once per frame by UpdateCoopState.
        private bool coopActive;
        private bool coopOtherKnown;
        private Vector2 coopOtherPos;
        private float coopOtherHeight;
        private IntPtr coopPanelRoot;
        private long coopSearchNextTicks;
        private EntityNodeKey coopPlayerKey;
        private long coopPlayerNextTicks;
        private readonly Stack<(IntPtr Node, int Depth)> coopPanelSearch = new();
        // Local co-op panel hunt (see ResolvePanel): how deep under LeftPanel/RightPanel to look,
        // how many children of one node are worth walking, and how often the hunt may run at all.
        private const int CoopSearchMaxDepth = 4;
        private const int CoopSearchMaxChildren = 100;
        private const long CoopSearchIntervalMs = 500;

        // How far off screen centre the local player must sit before co-op is assumed (Radar's value).
        private const float CoopOffCentrePx = 35f;

        // Prefer the rendered label without markup; 1.0 also exposes the raw text at +0x358.
        private const int RenderedTextOffset = 0x490;
        private const int NameWStringOffset = 0x358;
        private static readonly int UiElementChildrenOffset =
            (int)Marshal.OffsetOf<UiElementBaseOffset>(nameof(UiElementBaseOffset.ChildrensPtr));
        private static readonly int UiElementFlagsOffset =
            (int)Marshal.OffsetOf<UiElementBaseOffset>(nameof(UiElementBaseOffset.Flags));
        private const int IsVisibleBit = 0x0B;
        private const uint IsVisibleMask = 1u << IsVisibleBit; // = 0x800

        // ── Language-independent reward matching (BaseItemTypes layout re-verified live; see memory
        //    project-runecraft-overlay-ru-empty-dict) ──
        // The visible reward is shown only as LOCALIZED text, so matching that text to poe.ninja
        // (English) fails on non-English clients. We translate the localized name → the item's
        // language-independent BaseItemType.Id via the game's own MAIN BaseItemTypes table, whose Name
        // column is merged to the active-language strings at runtime:
        //   BaseItemType row (1.0 stride 0x16D):
        //     +0x00 → meta-path "Metadata/Items/.../<Id>" (Id last segment is the canonical key
        //             — its trailing digit, when present, encodes the currency tier:
        //             Regal=CurrencyUpgradeMagicToRare, Greater=…2, Perfect=…3).
        //     +0x20 → localized display-name buffer.
        //     +0x7c → +0x08 → art ".dds" path (one icon can cover 3 currency tiers, so we prefer
        //             +0x00's tiered Id and use the dds only as a fallback key).
        // The table is located by walking the FileRoot registry's pointer graph
        // to the dat-file handle whose path ends with "Balance/BaseItemTypes.dat" — NOT a per-language
        // overlay ("…/Russian/…"), whose rows lack the schema. Previously we hopped via the recipe
        // table's reward-FK at recipe+0x34, but that row layout drifts between patches (it broke the
        // whole dict, invisibly on EN where the English-name price fallback masked it). The dat handle:
        // in-module vtable at +0x00, path string at +0x08, {begin,end} rows-vector pointer at +0x28.
        private const int TableRowsVectorOffset = 0x28;    // table object → ptr to {begin,end} rows vector
        private const int DatPathOffset = 0x08;            // dat-file handle/table object → path string ptr
        private const int BaseItemTypeStride = 0x16D;
        private const int BaseItemTypeIdOffset = 0x00;     // → meta-path "Metadata/Items/.../<Id>"
        private const int BaseItemTypeNameOffset = 0x20;   // → localized display-name buffer
        private const int BaseItemTypeArtOffset = 0x7c;    // → sub-object; +0x08 → ".dds" art path
        private const int ArtSubPathOffset = 0x08;         //   art path = poe.ninja image-id

        // Combinations-panel row UiElement → its Expedition2Recipes_Row (live-verified back-ptr).
        private const int RecipeRowBackPtrOffset = 0x530;
        // Expedition2Recipes_Row → reward BaseItemType* (null = "random currency" / no fixed item).
        private const int RecipeRewardItemOffset = 0x2c;
        // Expedition2Recipes_Row → level band (i32 MinLevelReq / i32 MaxLevelReq).
        private const int RecipeMinLevelOffset = 0x24;
        private const int RecipeMaxLevelOffset = 0x28;

        private IntPtr processHandle = IntPtr.Zero;
        private int handlePid;

        private readonly List<Recipe> recipes = new();
        private ProviderPricingPass pricing = ProviderPricingPass.Capture(() => null);


        // {BaseItemType.Id (full meta path) → LOCALIZED display name}, built once per session from the
        // in-memory BaseItemTypes table (row Id @+0x00, localized Name @+0x20). Used by the Monolith
        // rewards window to show reward names in the client's language instead of the English catalog
        // json. Keyed by the FULL meta path because the catalog's reward.id is the full path
        // ("Metadata/Items/Currency/…"), which is unique (no last-segment collisions). Reset on process
        // change (language-specific). See obsidian poe2/Loaders.md (FileRoot route).
        private Dictionary<string, string> metaToLocalName = new(StringComparer.Ordinal);
        private DateTime metaToLocalNextTryUtc = DateTime.MinValue;
        private IEnumerator<ValueTuple>? localizedRewardNameScan;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");

        // Localization: JSON dictionaries in <plugin>/Localization/<lang-code>.json, keyed by the stable keys
        // used at the call sites. Resolves against GameHelper's selected UI language (OverlayLocalization.
        // CurrentLanguage), falling back to en-US.json and then the English literal passed as `fallback`.
        // Lazy so it's ready even if a Draw* runs before OnEnable. See obsidian fork-mods/runecraft-localization.
        private PluginLocalization? loc;
        private PluginLocalization Loc => this.loc ??= new PluginLocalization(this.DllDirectory);

        // Short helpers: L = plain string, LF = formatted (args). Fallback is the canonical English text, so the
        // plugin still reads correctly with NO json files present (English users need no Localization dir at all).
        private string L(string key, string fallback) => this.Loc.T(key, fallback);
        private string LF(string key, string fallback, params object[] args) => this.Loc.F(key, fallback, args);

        // Metadata substring identifying the persistent monolith device entity (used by the
        // Monolith reward window in RunecraftHelperCore.MonolithRewards.cs).
        private const string MonolithDevicePath = "Expedition2Encounter";

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<RunecraftHelperSettings>(content)
                                ?? new RunecraftHelperSettings();
            }

            this.EnsureRuneChainDefaults();
            this.profileRevision++;
            this.expNextScanUtc = DateTime.MinValue;
            this.pricing = ProviderPricingPass.Capture(() => PriceProviderRegistry.Current);
        }

        public override void OnDisable()
        {
            this.CancelRouteCompute();
            this.ResetMonolithScan();
            this.ResetHandle();
        }

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname)!);
            File.WriteAllText(this.SettingPathname, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        public override void DrawSettings()
        {
            ImGui.TextWrapped(this.L("settings.intro",
                            "RunecraftHelper: while the in-game Runeshape Combinations panel is open, the " +
                            "poe.ninja Exalted price is drawn on the right edge of each visible reward row. " +
                            "The reward name shown is the game's own (any client language)."));

            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.CollapsingHeader(this.Loc.Title("settings.price_provider", "Shared price provider", "rh_price_provider")))
            {
                var pricing = ProviderPricingPass.Capture(() => PriceProviderRegistry.Current);
                if (pricing.TryGetStatus(out var status))
                {
                    var state = status.IsFetching
                        ? this.L("status.syncing", "syncing...")
                        : this.L("status.ready", "ready");
                    ImGui.Text(this.LF("status.label", "Status: {0}", state));
                    ImGui.Text(this.LF("status.provider", "Provider: {0} ({1})", status.ProviderName, status.Source));
                    ImGui.Text(this.LF("status.league", "League: {0}", status.League));
                    ImGui.Text(this.LF("status.items_cached", "Items cached: {0}", status.ItemCount));
                    if (status.LastFetchUtc != DateTimeOffset.MinValue)
                    {
                        ImGui.Text(this.LF("status.updated_ago", "Updated {0} ago", FormatRelative(status.LastFetchUtc.UtcDateTime)));
                    }

                    ImGui.BeginDisabled(status.IsFetching);
                    if (ImGui.Button(this.L("settings.refresh_now", "Refresh now"))) pricing.RequestRefresh();
                    ImGui.EndDisabled();
                }
                else
                {
                    ImGui.TextColored(new Vector4(1f, .45f, .25f, 1f),
                        this.L("status.provider_unavailable", "NinjaPricer is unavailable. Enable it to show prices."));
                }
            }

            ImGui.Spacing();
            if (!ImGui.BeginTabBar("rh_settings_tabs"))
                return;

            if (ImGui.BeginTabItem(this.Loc.Title("tab.monoliths", "Runestone monoliths", "rh_tab_monoliths")))
            {
                ImGui.Spacing();

                ImGui.TextDisabled(this.L("mono.map_value_hint", "Paints each monolith's best value (ex) on the large-map overlay"));
                ImGui.Checkbox(this.L("mono.draw_on_map", "Draw value on map overlay"), ref this.Settings.DrawMonolithValueOnMap);
                if (this.Settings.DrawMonolithValueOnMap)
                {
                    ImGui.Indent();
                    ImGui.Checkbox(this.L("mono.show_holes_on_map", "Show socket count"), ref this.Settings.ShowHoleCountOnMap);
                    ImGui.TextDisabled(this.L("mono.show_holes_hint", "Prefixes the label with the socket count: \"[5] 49 ex\""));
                    ImGui.Spacing();
                    ImGui.Checkbox(this.L("mono.chosen_rune_on_map", "Name the committed rune"),
                                   ref this.Settings.ShowChosenRuneOnMap);
                    ImGui.TextDisabled(this.L("mono.chosen_rune_hint",
                        "A monolith whose chosen recipe is not its best-paying one was taken for the rune,\n" +
                        "so the label names that rune instead of a price that undersells it: \"[5] Opulent\".\n" +
                        "A monolith sealed by a currency reroll shows both, since neither can change any\n" +
                        "more and its recipe was force-picked at random: \"[5] 49 ex | Opulent\"."));
                    ImGui.Unindent();
                }

                ImGui.Spacing();

                // Just the toggle — which runes are worth showing comes from the rune-chain weight table
                // (Expedition tab), so there is no second rune list to keep in sync with it.
                ImGui.Checkbox(this.L("mono.show_glow_runes", "Show glow runes"), ref this.Settings.ShowGlowRunes);
                if (this.Settings.ShowGlowRunes)
                    ImGui.TextDisabled(this.L("mono.glow_hint",
                        "Labels a monolith on the large map with the rune(s) it would propagate from its gold\n" +
                        "socket, best first, joined by \" | \". Only runes the rune-chain table values above\n" +
                        "1.00 are shown — a monolith with nothing worth propagating stays unlabelled."));

                ImGui.Separator();
                ImGui.Spacing();

                ImGui.Checkbox(this.L("mono.show_rewards", "Show monolith reward window"), ref this.Settings.ShowMonolithRewards);
                if (this.Settings.ShowMonolithRewards)
                {
                    // Price overlay controls live here — they tint / position the per-recipe price text drawn on the
                    // in-game Runeshape Combinations panel (the monolith reward overlay).
                    int colorMode = (int)this.Settings.ColorMode;
                    // Combo items are null-separated for ImGui; keep the \0 joins in C# and localize each item on
                    // its own key (avoids fragile \0 escapes inside the JSON dictionaries).
                    string priceItems = this.L("mono.price_off", "Off") + "\0" +
                                        this.L("mono.price_relative", "Relative (vs. median on screen)") + "\0" +
                                        this.L("mono.price_absolute", "Absolute (Exalted thresholds)") + "\0";
                    if (ImGui.Combo(this.L("mono.price_color", "Price color"), ref colorMode, priceItems))
                        this.Settings.ColorMode = (RewardColorMode)colorMode;

                    ImGui.SliderFloat(this.L("mono.price_x", "Price X offset"), ref this.Settings.OverlayXOffset, -400f, 400f, "%.0f px");

                    ImGui.SliderFloat(this.L("mono.hide_under", "Hide rewards under (ex)"), ref this.Settings.MonolithRewardsMinExalted, 0f, 50f, "%.0f ex");

                    ImGui.InputFloat(this.L("mono.highlight_threshold", "Highlight threshold (ex)"), ref this.Settings.MonolithHighlightThreshold, 1f, 10f, "%.0f");
                    if (this.Settings.MonolithHighlightThreshold < 0f) this.Settings.MonolithHighlightThreshold = 0f;
                    ImGui.TextDisabled(this.L("mono.highlight_threshold_hint",
                        "Tints a monolith's header by its best reward value: green at/above the\n" +
                        "threshold, yellow from 0.6× up to it, none below. 0 = off (use Price color)."));
                }

                //ImGui.Checkbox("Show monolith debug window", ref this.Settings.ShowWindow);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem(this.Loc.Title("tab.expedition", "Expedition", "rh_tab_expedition")))
            {
                ImGui.Spacing();

                ImGui.TextDisabled(this.L("exp.planner_caption", "Explosive-chain route planner"));
                ImGui.Checkbox(this.L("exp.show_planner", "Show route planner"), ref this.Settings.ShowExpeditionPlanner);
                if (this.Settings.ShowExpeditionPlanner)
                {
                    ImGui.TextDisabled(this.L("exp.planner_hint", "A planner window appears while the in-game explosive HUD is visible"));

                    // Run hotkey. Kept next to the planner toggle rather than on a general "input" page: it is
                    // meaningless unless the planner is on, and the key only does anything inside an expedition.
                    ImGui.Checkbox(this.L("exp.run_hotkey", "Run hotkey"), ref this.Settings.ExpPlannerRunHotkeyEnabled);
                    if (this.Settings.ExpPlannerRunHotkeyEnabled)
                    {
                        ImGui.Indent();
                        ImGui.SetNextItemWidth(220f);
                        ImGuiHelper.NonContinuousEnumComboBox(this.L("exp.run_hotkey_key", "Key"), ref this.Settings.ExpPlannerRunHotkey);
                        ImGui.TextDisabled(this.L("exp.run_hotkey_hint",
                            "Rebuilds the route without the mouse, and works while the planner window is\n" +
                            "collapsed. It listens only during an expedition, before the detonator is\n" +
                            "pressed, so a key the game uses elsewhere (Shift) is usually fine here."));
                        ImGui.Unindent();
                    }
                    if(ImGui.CollapsingHeader(this.Loc.Title("exp.reward_profile", "Reward / target profile", "rh_exp_reward"))) {
                        this.DrawExpeditionTargetProfileSettings();
                    }

                    if(ImGui.CollapsingHeader(this.Loc.Title("exp.buff_profile", "Relic buff profile", "rh_exp_buff"))) {
                        this.DrawExpeditionBuffProfileSettings();
                    }

                    // Rune-chain valuation is a route-planning input (it values the chain of monsters the
                    // explosives unearth), so it lives with the planner and is gated on it.
                    this.DrawRuneChainSection();
                }

                // Separator sits outside the planner gate so Debug is always set off from the section above
                // it, planner on or off.
                ImGui.Separator();
                ImGui.Spacing();

                if (ImGui.CollapsingHeader(this.Loc.Title("common.debug", "Debug", "rh_exp_debug")))
                {
                    //ImGui.Checkbox("Show Expedition debug window", ref this.Settings.ShowExpeditionDebug);
                    ImGui.Checkbox(this.L("exp.show_grid_value", "Show grid value"), ref this.Settings.ShowExpeditionGridValue);
                    //ImGui.Checkbox("Show path blockers (gates)", ref this.Settings.ShowExpeditionGates);
                    //if (this.Settings.ShowExpeditionGates)
                    //{
                    //    ImGui.TextDisabled("Paints, on the large map (Tab), the footprint of each TriggerableBlockage\n" +
                    //        "terrain object — the hole it punches in the walkable grid. Red = still blocking,\n" +
                    //        "green dot = open. Visualization + route now uses blast-opened paths (WIP).");
                    //    ImGui.Indent();
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("flood max radius", ref this.Settings.ExpGateFloodMaxRadius, 5, 120);
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("flood max cells", ref this.Settings.ExpGateFloodMaxCells, 100, 8000);
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("disk fallback radius", ref this.Settings.ExpGateDiskRadius, 2, 40);
                    //    ImGui.TextDisabled("Tune until the red footprint covers the blocker (re-floods live).");
                    //    ImGui.Unindent();
                    //}

                    //ImGui.Checkbox("Show weight heatmap (all)", ref this.Settings.ShowExpeditionHeatmap);
                    //ImGui.Checkbox("Show marker heatmap (non-monolith)", ref this.Settings.ShowExpeditionHeatmapMarkers);
                    //if (this.Settings.ShowExpeditionHeatmap || this.Settings.ShowExpeditionHeatmapMarkers)
                    //{
                    //    ImGui.Indent();
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("heatmap radius", ref this.Settings.ExpHeatmapRadius, 20, 200);
                    //    ImGui.TextDisabled("Dumps expedition_inventory.txt.");
                    //    ImGui.Unindent();
                    //}

                    ImGui.Checkbox(this.L("exp.show_spine", "Show route spine (Router)"), ref this.Settings.ShowExpeditionSpine);
                    if (this.Settings.ShowExpeditionSpine)
                        ImGui.TextDisabled(this.L("exp.spine_hint",
                            "Large map (Tab): draws the Router's strict-spine polyline (cyan) — the path\n" +
                            "walked (detonator → anchors), shown separately from the charge placements."));

                    ImGui.Checkbox(this.L("exp.log_planner", "Log planner decisions"), ref this.Settings.ExpLogPlanner);
                    if (this.Settings.ExpLogPlanner)
                    {
                        ImGui.TextDisabled(this.L("exp.log_hint",
                            "Writes a full decision trace on each Run (every candidate, its score,\n" +
                            "rejections, gate openings, final pick) to expedition_planner_log.txt in the\n" +
                            "plugin folder. For debugging why the route chose a path."));
                        if (this.expLogLines > 0)
                        {
                            ImGui.TextDisabled(this.LF("exp.log_lines", "planner log: {0} lines", this.expLogLines));
                            ImGui.SameLine();
                            if (ImGui.SmallButton(this.L("exp.open_log", "open log")))
                            {
                                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(this.expLogPath) { UseShellExecute = true }); }
                                catch { /* ignore */ }
                            }

                            ImGui.SameLine();
                            if (ImGui.SmallButton(this.L("exp.copy_path", "copy path"))) ImGui.SetClipboardText(this.expLogPath);
                        }
                    }
                }

                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        public override void DrawUI()
        {
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                this.recipes.Clear();
                this.CancelRouteCompute();
                this.ResetMonolithScan();
                return;
            }

            // When neither the game nor GameHelper is the foreground window the game hides its
            // panels; our overlay must follow suit, otherwise the price text floats over the
            // desktop / other apps (the game stays InGameState while alt-tabbed out).
            if (!Core.Process.Foreground)
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                if (process.MainWindowHandle != GetForegroundWindow())
                {
                    this.recipes.Clear();
                    return;
                }
            }

            if (!this.EnsureProcess()) return;
            this.pricing = ProviderPricingPass.Capture(() => PriceProviderRegistry.Current);

            // Local co-op state first: both the panel walk below and every large-map overlay need it,
            // and resolving it costs an entity scan -- so it happens exactly once per frame.
            this.UpdateCoopState();

            // Resolve the Runeshape Combinations panel first: a non-zero result means it's open (the
            // fp-walk's gate requires a visible window-container). The monolith map labels use this to
            // hide themselves while the panel is up (HideMapValueWhenPanelOpen).
            var panel = this.ResolvePanel();
            bool panelOpen = panel != IntPtr.Zero;

            // Monolith windows (rewards list + per-monolith debug dump). Both are driven by the same
            // scan inside DrawMonolithRewards; ShowWindow now opens the monolith debug window. The
            // locked-recipe highlight also needs the scan (to know each nearby station's locked recipe).
            bool wantLockHighlight = panelOpen && this.Settings.HighlightLockedRecipeInPanel;
            if (this.Settings.ShowMonolithRewards || this.Settings.ShowWindow || this.bugReportOpen ||
                this.Settings.DrawMonolithValueOnMap || this.Settings.ShowGlowRunes || wantLockHighlight)
                this.DrawMonolithRewards(panelOpen);

            // Which monolith's panel is open? Distance is NOT a discriminator — several monoliths can sit
            // together and any be opened from one spot. The open monolith's station carries a panel-open
            // listener (read in the scan); if that monolith is also sealed, take its locked recipe metaId.
            if (wantLockHighlight)
            {
                this.ResolveLockedPanelReward();
            }
            else
            {
                this.lockedPanelMetaId = string.Empty;
                this.lockedPanelName = string.Empty;
            }

            // Expedition planner (WIP) — runs independently of the Runeshape Combinations panel, so do it
            // before the panel-open early-return below.
            if (this.Settings.ShowExpeditionDebug || this.Settings.ShowExpeditionGridValue ||
                this.Settings.ShowExpeditionPlanner || this.Settings.ShowExpeditionGates ||
                this.Settings.ShowExpeditionProps ||
                this.Settings.ShowExpeditionHeatmap || this.Settings.ShowExpeditionHeatmapMarkers)
                this.ExpeditionTick();

            if (!panelOpen)
            {
                this.recipes.Clear();
                return;
            }

            this.ReadVisibleRecipes(panel);
            if (this.recipes.Count == 0) return;

            this.DrawOverlay(panel);
        }

        // ── Panel resolution ──────────────────────────────────────────────

        // In local co-op the panel is no longer a GameUi child: each player's UI hangs off
        // LeftPanel / RightPanel, so the walk needs a second set of roots. That search is gated,
        // cached and throttled rather than simply chained on, because ResolvePanel runs EVERY frame
        // and a zero result is what tells the caller the panel is CLOSED -- the miss path is the
        // normal case, not the exception, so anything expensive on it costs frames all session.
        private IntPtr ResolvePanel()
        {
            var gameUi = Core.States.InGameStateObject.GameUi.Address;
            this.resolvedViewport = IntPtr.Zero;
            if (gameUi == IntPtr.Zero) return IntPtr.Zero;

            var res = this.WalkFp(gameUi, 0);
            if (res != IntPtr.Zero) return res;

            if (!this.coopActive) return IntPtr.Zero;

            // A root that produced a hit stays valid while the co-op layout does.
            if (this.coopPanelRoot != IntPtr.Zero)
            {
                res = this.WalkFp(this.coopPanelRoot, 0);
                if (res != IntPtr.Zero) return res;
            }

            var ui = Core.States.InGameStateObject.GameUi;
            ReadOnlySpan<IntPtr> roots = [ui.LeftPanel.Address, ui.RightPanel.Address];

            // The observed co-op layout, tried directly before any scanning.
            foreach (var root in roots)
            {
                if (root == IntPtr.Zero) continue;
                var known = this.GetChild(this.GetChild(this.GetChild(root, 3), 8), 0);
                if (known == IntPtr.Zero) continue;
                res = this.WalkFp(known, 0);
                if (res != IntPtr.Zero)
                {
                    this.coopPanelRoot = known;
                    return res;
                }
            }

            // A layout change can require thousands of remote reads. Resume the
            // depth-limited search next frame rather than blocking a render pass.
            if (this.coopPanelSearch.Count == 0)
            {
                if (Environment.TickCount64 < this.coopSearchNextTicks) return IntPtr.Zero;
                this.coopSearchNextTicks = Environment.TickCount64 + CoopSearchIntervalMs;
                foreach (var root in roots)
                    if (root != IntPtr.Zero) this.coopPanelSearch.Push((root, CoopSearchMaxDepth));
            }

            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (this.coopPanelSearch.TryPop(out var entry))
            {
                res = this.WalkFp(entry.Node, 0);
                if (res != IntPtr.Zero)
                {
                    this.coopPanelRoot = entry.Node;
                    this.coopPanelSearch.Clear();
                    return res;
                }

                if (entry.Depth > 0 &&
                    this.TryReadStdVector(entry.Node + UiElementChildrenOffset, out var first, out var last))
                {
                    long count = ((long)last - (long)first) / IntPtr.Size;
                    if (count > 0 && count <= CoopSearchMaxChildren)
                    {
                        for (int i = (int)count - 1; i >= 0; i--)
                        {
                            var child = this.ReadPtr(first + (i * IntPtr.Size));
                            if (child != IntPtr.Zero) this.coopPanelSearch.Push((child, entry.Depth - 1));
                        }
                    }
                }
                if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2) break;
            }
            return IntPtr.Zero;
        }

        private IntPtr WalkFp(IntPtr parentAddr, int step)
        {
            if (step == PanelFlagFingerprints.Length)
                return this.IsRecipesContainer(parentAddr) ? parentAddr : IntPtr.Zero;

            if (!this.TryReadStdVector(parentAddr + UiElementChildrenOffset, out var first, out var last))
                return IntPtr.Zero;
            long n = ((long)last - (long)first) / 8;
            if (n <= 0 || n > 4000) return IntPtr.Zero;

            uint target = PanelFlagFingerprints[step] | IsVisibleMask;
            for (int i = 0; i < n; i++)
            {
                var child = this.ReadPtr(first + (nint)(i * 8));
                if (!this.TryReadFlags(child, out var flags) || flags != target) continue;

                var panel = this.WalkFp(child, step + 1);
                if (panel == IntPtr.Zero) continue;
                if (step == ViewportStep) this.resolvedViewport = child;
                return panel;
            }
            return IntPtr.Zero;
        }

        // Terminal validation: the first child of a recipe row is its reward label.
        // Requiring at least one child to yield a non-empty label distinguishes it from
        // unrelated siblings that share the same 0x00502EF1 fingerprint but contain no rows.
        private bool IsRecipesContainer(IntPtr addr)
        {
            if (!this.TryReadStdVector(addr + UiElementChildrenOffset, out var first, out var last)) return false;
            long n = ((long)last - (long)first) / 8;
            if (n <= 0 || n > 4000) return false;

            for (int i = 0; i < n; i++)
            {
                var row = this.ReadPtr(first + (nint)(i * 8));
                if (row == IntPtr.Zero) continue;
                var label = this.GetChild(row, 0);
                if (label == IntPtr.Zero) continue;
                if (!string.IsNullOrEmpty(this.ReadLabelText(label)))
                    return true;
            }
            return false;
        }

        // The recipes container itself uses index 0 for the row's label — that index is stable
        // because each row has a fixed layout (label first, then rune icons).
        private IntPtr GetChild(IntPtr addr, int index)
        {
            if (addr == IntPtr.Zero) return IntPtr.Zero;
            if (!this.TryReadStdVector(addr + UiElementChildrenOffset, out var first, out var last)) return IntPtr.Zero;
            long n = ((long)last - (long)first) / 8;
            if (index < 0 || index >= n) return IntPtr.Zero;
            return this.ReadPtr(first + (nint)(index * 8));
        }

        // ── Reading rows ──────────────────────────────────────────────────

        private void ReadVisibleRecipes(IntPtr panel)
        {
            this.recipes.Clear();
            if (!this.TryReadStdVector(panel + UiElementChildrenOffset, out var first, out var last)) return;
            long n = ((long)last - (long)first) / 8;
            if (n <= 0 || n > 4000) return;

            for (int i = 0; i < n; i++)
            {
                var row = this.ReadPtr(first + (nint)(i * 8));
                if (row == IntPtr.Zero) continue;
                if (!this.IsUiElementVisible(row)) continue;

                var label = this.GetChild(row, 0);
                if (label == IntPtr.Zero) continue;

                var raw = this.ReadLabelText(label);
                if (string.IsNullOrEmpty(raw)) continue;

                // Count ("Nx ") is digits — locale-independent — so keep parsing it from the label.
                ParseNameAndCount(raw, out var count, out var name);

                // Use the recipe's BaseItemType rather than matching localized label text.
                string metaId = string.Empty, ddsArt = string.Empty, recipeId = string.Empty;
                var recipe = this.ReadPtr(row + RecipeRowBackPtrOffset);
                if (recipe != IntPtr.Zero)
                {
                    // Recipe row +0x00 → language-independent Id ("4Slot…"); used to look up the offline
                    // catalog for the glow-rune panel label (see GlowRuneLabelForRecipe).
                    recipeId = this.ReadUtf16Z(this.ReadPtr(recipe), 64);
                    var bit = this.ReadPtr(recipe + RecipeRewardItemOffset);
                    if (bit != IntPtr.Zero)
                    {
                        metaId = LastMetaSegment(this.ReadUtf16Z(this.ReadPtr(bit + BaseItemTypeIdOffset), 128));
                        var artSub = this.ReadPtr(bit + BaseItemTypeArtOffset);
                        if (artSub != IntPtr.Zero)
                            ddsArt = ArtIdFromDdsPath(this.ReadUtf16Z(this.ReadPtr(artSub + ArtSubPathOffset), 128));
                        var bitName = this.ReadUtf16Z(this.ReadPtr(bit + BaseItemTypeNameOffset), 64);
                        if (!string.IsNullOrEmpty(bitName)) name = bitName; // localized reward name (locked-match fallback)
                    }
                    // bit == 0 → "random currency": no fixed BaseItemType. Keep the label name; it has no price.
                }
                // RowAddress is the visible row UiElement — re-resolved every frame here, so the
                // overlay always draws against fresh (post-scroll) screen coordinates. Name is kept
                // only as a localized-name price fallback; it is never displayed.
                this.recipes.Add(new Recipe(count, row, metaId, ddsArt, name, recipeId));
            }
        }


        // Walk the FileRoot graph and index its rows in slices. Gate path reads on the
        // table vtable so normal heap nodes don't require remote string reads.
        private IEnumerable<ValueTuple> ScanLocalizedRewardNames(IntPtr fileRoot)
        {
            IntPtr table = IntPtr.Zero;
            var seen = new HashSet<long> { (long)fileRoot };
            var queue = new Queue<(IntPtr Address, int Depth)>();
            queue.Enqueue((fileRoot, 0));
            var buffer = new byte[0x180];
            const int MaxNodes = 80000;
            while (queue.TryDequeue(out var node))
            {
                var (address, depth) = node;
                if (IsExeAddr(this.ReadPtr(address)) &&
                    this.ReadUtf16Z(this.ReadPtr(address + DatPathOffset), 96)
                        .EndsWith("Balance/BaseItemTypes.dat", StringComparison.Ordinal))
                {
                    table = address;
                    break;
                }

                if (depth < 8 && seen.Count < MaxNodes &&
                    ReadProcessMemory(this.processHandle, address, buffer, (uint)buffer.Length, out var read))
                {
                    for (int offset = 0; offset + 8 <= read && seen.Count < MaxNodes; offset += 8)
                    {
                        long child = BitConverter.ToInt64(buffer, offset);
                        if ((ulong)child >= 0x10000 && (ulong)child <= 0x7FFFFFFFFFFF && seen.Add(child))
                            queue.Enqueue(((IntPtr)child, depth + 1));
                    }
                }
                yield return default;
            }

            if (table == IntPtr.Zero) yield break;
            var vector = this.ReadPtr(table + TableRowsVectorOffset);
            var begin = this.ReadPtr(vector);
            long bytes = (long)this.ReadPtr(vector + 8) - (long)begin;
            if (begin == IntPtr.Zero || bytes <= 0 || bytes % BaseItemTypeStride != 0 ||
                bytes / BaseItemTypeStride > 200000) yield break;

            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            for (long offset = 0; offset < bytes; offset += BaseItemTypeStride)
            {
                var row = begin + (nint)offset;
                var id = this.ReadUtf16Z(this.ReadPtr(row + BaseItemTypeIdOffset), 128);
                if (id.Length > 0)
                {
                    var name = this.ReadUtf16Z(this.ReadPtr(row + BaseItemTypeNameOffset), 64).Trim();
                    if (name.Length >= 2) names[id] = name;
                }
                yield return default;
            }

            this.metaToLocalName = names;
        }

        // True for addresses inside a loaded module (exe/dll) — user-mode module region is ≥ ~0x7FF0…,
        // far above heap allocations (~0x000002…). Cheap gate for "looks like a vtable".
        private static bool IsExeAddr(IntPtr p) => (ulong)p >= 0x7FF000000000ul && (ulong)p < 0x800000000000ul;

        // Read a NUL-terminated UTF-16 string from a raw buffer pointer (the .dat string-column layout
        // — a direct char* into the file's string heap, not an MSVC std::wstring).
        private string ReadUtf16Z(IntPtr ptr, int maxChars)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            ulong u = (ulong)ptr;
            if (u < 0x10000 || u > 0x7FFFFFFFFFFF) return string.Empty;
            var buf = new byte[maxChars * 2];
            if (!ReadProcessMemory(this.processHandle, ptr, buf, (uint)buf.Length, out var read)) return string.Empty;
            var chars = MemoryMarshal.Cast<byte, char>(buf.AsSpan(0, read));
            var end = chars.IndexOf('\0');
            return new string(end >= 0 ? chars[..end] : chars);
        }

        // ── Drawing (overlay) ─────────────────────────────────────────────
        //
        // The host resolves the shared container origin, including the viewport's
        // PositionModifier (scroll) and horizontal letterboxing. Do not add scroll twice.

        // Scratch list of resolved rows, rebuilt each frame (kept as a field to avoid per-frame allocs).
        // Locked = this row is the sealed monolith's locked-in recipe (gold-bordered).
        // Two INDEPENDENT signals per row, deliberately not merged into one number:
        //   BestPrice — highest reward price (green frame, unchanged behaviour);
        //   BestRune  — this row's recipe would drop the best-valued rune on the monolith's gold
        //               (propagating) socket → amber frame around the rune name, no figures.
        // A row can carry either, both, or neither; the player weighs price against chain themselves.
        private readonly List<(Vector2 Pos, Vector2 Size, double Total, bool Priced, bool Locked, string Rune, bool BestPrice, bool BestRune, uint RuneColor)> overlayRows = new();

        // Priced rows for the current frame (RowAddress + total), built BEFORE geometry is resolved so
        // the Relative-mode median is computed over the full priced set, independent of whether any
        // individual row's screen geometry read succeeds this frame. Locked: see overlayRows.
        // RuneMult = the propagated rune's effective loot multiplier (1.0 = none / no rune), the ranking
        // key for the BestRune frame. ChainRune distinguishes a chain-resolved propagating rune (tinted by
        // its class) from the older glow-rune SCOUTING label, which keeps its plain amber.
        // One panel row's overlay content. Priced says whether Total means anything: a row whose reward has
        // no poe.ninja price still belongs here, because the RUNE it would propagate is knowledge of its own
        // and does not come from the price. Tying the two together hid the rune on every unpriced row -- and
        // on a panel of nothing but unpriced rewards (a rune-reward panel) it hid the whole overlay.
        private readonly List<(IntPtr Addr, double Total, bool Priced, bool Locked, string Rune, double RuneMult, bool ChainRune)> rowScratch = new();

        // Last-good screen geometry per row UiElement. A single ReadProcessMemory miss on a live client
        // would otherwise blank or teleport that row's price for a frame; instead we reuse the previous
        // good (pos, size) for up to MaxStaleGeomFrames frames. Reused ONLY on a read failure — a row
        // the game reports hidden is dropped at once, so a scrolled-off row never ghosts.
        private readonly Dictionary<long, (Vector2 Pos, Vector2 Size, int StaleFrames)> lastGoodGeom = new();
        private const int MaxStaleGeomFrames = 6;

        private const uint ColorWhite = 0xFFFFFFFFu;
        private const uint ColorGreen = 0xFF55FF55u;
        private const uint ColorYellow = 0xFF55FFFFu;
        private const uint ColorRed = 0xFF4040FFu;
        private const uint ColorShadow = 0xCC000000u;
        private const uint ColorPriceBg = 0xE6000000u; // 90%-opaque black plate behind the price text
        private const uint ColorGold = 0xFF00D7FFu;     // gold border on the sealed monolith's locked row
        private const uint ColorGlowRune = 0xFF4DCCFFu;  // amber — watched-rune name after the price (matches the map label)
        // Rune-chain tinting of that name, so "no good rune here" is distinguishable from "not working"
        // without printing a single figure. Amber (above) = gains loot down the chain; grey = pure danger,
        // no loot effect (most runes, and any rune absent from the weight table); red = a net cost to
        // propagate (Wisdom's experience-only).
        private const uint ColorRuneNeutral = 0xFF9A9A9Au;

        // Reward metaId of the locked recipe for the sealed monolith the open panel belongs to (the
        // closest monolith). Set each frame in DrawUI; a visible panel row whose MetaId matches gets a
        // gold border. Empty = not a sealed monolith / highlight disabled → no border.
        private string lockedPanelMetaId = string.Empty;
        // Reward NAME of that locked recipe — the fallback match key. Rune/SoulCore rewards read an
        // empty BaseItemType.Id (so MetaId is blank for the whole rune panel); the localized name is the
        // only identity shared between the offline recipe catalog and the live panel rows for them.
        private string lockedPanelName = string.Empty;
        // Alpha for the plate behind the monolith price on the large-map overlay. Matches the LootTracker
        // map/hideout bars (their BarOpacity default); the plate uses the theme's WindowBg colour at this
        // alpha, computed live in DrawMonolithMapLabels.
        private const float MonolithMapBgAlpha = 0.55f;

        private void DrawOverlay(IntPtr panel)
        {
            this.overlayRows.Clear();
            if (!PluginUiElementReflection.TryGetAbsoluteRect(this.resolvedViewport, out var vpPos, out var vpSize) ||
                !PluginUiElementReflection.TryGetAbsoluteRect(panel, out var origin, out var panelSize) ||
                !this.TryReadUiBase(panel, out var container) ||
                container.UnscaledSize.X <= 0 || container.UnscaledSize.Y <= 0) return;

            var scale = panelSize / new Vector2(container.UnscaledSize.X, container.UnscaledSize.Y);

            // 1) Resolve prices first (lock-guarded, stable). The Relative-mode median is computed over
            //    this full priced set — NOT over the rows whose geometry happens to resolve this frame —
            //    so a transient geometry read miss can't shift the colour thresholds and flip every
            //    row green/yellow/red.
            this.rowScratch.Clear();
            foreach (var r in this.recipes)
            {
                bool priced = this.TryGetRecipePrice(in r, out var unit);

                // Match the locked row on metaId when it's available, else fall back to the reward
                // name (rune/SoulCore rewards have a blank live MetaId -- see lockedPanelName).
                bool locked =
                    (this.lockedPanelMetaId.Length > 0 &&
                     string.Equals(r.MetaId, this.lockedPanelMetaId, StringComparison.Ordinal)) ||
                    (this.lockedPanelName.Length > 0 &&
                     string.Equals(r.Name, this.lockedPanelName, StringComparison.Ordinal));
                // Watched rune this recipe would place on the open monolith's glowing socket (empty if none).
                string rune = this.GlowRuneLabelForRecipe(r.Id);
                // Rune-chain: the gold socket is a POSITION, so we know which rune this recipe would
                // propagate even before the player picks anything. Its label wins over the scouting one
                // (it names the rune that actually propagates, not merely a watched one).
                double runeMult = 1.0;
                bool chainRune = this.TryGetPropagatedRuneForRecipeId(
                    r.Id, out var pRune, out var pMult, out var pTaken);
                if (chainRune)
                {
                    // Spell out WHY a strong-looking rune is drawn plain: it is already propagating in
                    // this chain (locked in on another monolith, or on one detonated earlier), and the
                    // same runeshape modifier does not stack with itself.
                    rune = pTaken
                        ? pRune + " " + this.L("panel.rune_taken", "(taken)")
                        : pRune;
                    runeMult = pMult;
                }

                // A row earns its place with EITHER piece of information. The rune matters most exactly
                // where the price is missing: league runeshape rewards carry no poe.ninja price at all, so
                // the panel the player is standing in front of was the one telling them nothing.
                if (!priced && string.IsNullOrEmpty(rune)) continue;
                this.rowScratch.Add((r.RowAddress, priced ? unit * Math.Max(1, r.Count) : 0.0,
                                     priced, locked, rune, runeMult, chainRune));
            }

            if (this.rowScratch.Count == 0) return;

            // Best PRICE (green frame below) — the highest-priced offered row, computed over the full priced
            // set so it is independent of which rows' geometry resolves this frame.
            double bestTotal = double.NegativeInfinity;
            foreach (var p in this.rowScratch) if (p.Priced && p.Total > bestTotal) bestTotal = p.Total;

            // Best RUNE (amber frame around the rune name) — the strongest rune any offered row can drop on
            // the gold socket. Only a rune that actually gains loot qualifies (> 1.0), so a panel where the
            // only propagatable rune is Wisdom (multiplier below 1) frames nothing. Ties frame all.
            double bestRuneMult = 1.0;
            foreach (var p in this.rowScratch) if (p.RuneMult > bestRuneMult) bestRuneMult = p.RuneMult;

            double median = 0;
            if (this.Settings.ColorMode == RewardColorMode.Relative)
                median = MedianOf(this.rowScratch);

            // 2) Resolve each row's screen geometry, falling back to its last-good (pos, size) for a few
            //    frames on a read miss so the price doesn't blink out or teleport on a single bad read.
            foreach (var (addr, total, priced, locked, rune, runeMult, chainRune) in this.rowScratch)
            {
                if (!this.TryResolveRowGeometry(addr, in container, origin, scale, out var pos, out var size)) continue;
                bool bestPrice = priced && total >= bestTotal && bestTotal > double.NegativeInfinity;
                bool bestRune = bestRuneMult > 1.0 && runeMult >= bestRuneMult;
                // A scouting-only label keeps its plain amber; a chain-resolved rune is tinted by class.
                uint runeColor = !chainRune ? ColorGlowRune
                    : runeMult > 1.0 ? ColorGlowRune
                    : runeMult < 1.0 ? ColorRed
                    : ColorRuneNeutral;
                this.overlayRows.Add((pos, size, total, priced, locked, rune, bestPrice, bestRune, runeColor));
            }
            if (this.overlayRows.Count == 0) return;

            // Draw at an explicit per-row pixel size via the font-size AddText overload, rather than
            // mutating the shared font's global Scale per iteration (that leaks ImGui font state
            // between rows and makes the size flip-flop). The ambient font size is read once and used
            // only to scale the measured text width.
            var drawList = ImGui.GetForegroundDrawList();
            var font = ImGui.GetFont();
            float ambient = ImGui.GetFontSize();

            // Scrolled-off rows still have the visible bit set.
            foreach (var row in this.overlayRows)
            {
                float centreY = row.Pos.Y + row.Size.Y * 0.5f;
                if (centreY < vpPos.Y || centreY > vpPos.Y + vpSize.Y) continue;

                // Scale the text to the row height so it reads at any UI scale.
                float fontPx = Math.Clamp(row.Size.Y * 0.5f, 12f, 40f);
                float k = fontPx / ambient;
                string text = row.Priced ? FormatExalted(row.Total) : string.Empty;

                // An unpriced row occupies no width at the price anchor, so the rune plate below slides into
                // the place the price box would have held -- the row's right end, where the eye already is.
                var ts = row.Priced ? ImGui.CalcTextSize(text) * k : Vector2.Zero;
                float lineH = ts.Y > 0f ? ts.Y : ImGui.CalcTextSize("0").Y * k;
                // Names are right-aligned all the way to the row edge.
                float x = row.Pos.X + row.Size.X + 10f * k + this.Settings.OverlayXOffset;
                float y = row.Pos.Y + (row.Size.Y - lineH) * 0.5f;
                var at = new Vector2(x, y);
                var bgPad = new Vector2(4f * k, 2f * k);

                if (row.Priced)
                {
                    uint color = this.PickColor(row.Total, median);
                    drawList.AddRectFilled(at - bgPad, at + ts + bgPad, ColorPriceBg, 3f * k);

                    // Best PRICE: green frame. Drawn as an OUTER ring (offset beyond the gold box) so it never
                    // overlaps the locked-recipe gold frame -- when the best row IS the locked row you see green
                    // outside + gold inside; otherwise each ring sits on its own row.
                    if (row.BestPrice)
                    {
                        var gp = bgPad + new Vector2(2f * k, 2f * k);
                        drawList.AddRect(at - gp, at + ts + gp, ColorGreen, 4f * k, ImDrawFlags.None, 2f * k);
                    }

                    if (row.Locked)
                    {
                        // Sealed monolith: ring the locked-in recipe's price box in gold so it's obvious
                        // which of the listed combinations the monolith will actually produce.
                        drawList.AddRect(at - bgPad, at + ts + bgPad, ColorGold, 3f * k, ImDrawFlags.None, 2f * k);
                    }

                    drawList.AddText(font, fontPx, at + new Vector2(1f, 1f), ColorShadow, text);
                    drawList.AddText(font, fontPx, at, color, text);
                }

                // Glow-rune label: this recipe places a watched / propagating rune on the monolith's gold
                // socket — write its NAME AFTER the price, on its own transparent plate (same style as the
                // price box). No figures here on purpose: price and chain are two separate decisions, and
                // mixing them into one number hid which was which.
                if (!string.IsNullOrEmpty(row.Rune))
                {
                    var rts = ImGui.CalcTextSize(row.Rune) * k;
                    var rat = new Vector2(row.Priced ? at.X + ts.X + bgPad.X + (8f * k) : at.X, y);
                    drawList.AddRectFilled(rat - bgPad, rat + rts + bgPad, ColorPriceBg, 3f * k);

                    // Best rune: ring the NAME plate in the rune text's own colour, mirroring the green
                    // price ring. Green says "most valuable reward", amber says "strongest chain rune" —
                    // the two can land on different rows, which is exactly the trade-off to see.
                    if (row.BestRune)
                        drawList.AddRect(rat - bgPad, rat + rts + bgPad, ColorGlowRune, 3f * k, ImDrawFlags.None, 2f * k);
                    else if (row.Locked && !row.Priced)
                        drawList.AddRect(rat - bgPad, rat + rts + bgPad, ColorGold, 3f * k, ImDrawFlags.None, 2f * k);

                    drawList.AddText(font, fontPx, rat + new Vector2(1f, 1f), ColorShadow, row.Rune);
                    drawList.AddText(font, fontPx, rat, row.RuneColor, row.Rune);
                }
            }
        }

        // Resolve a row's screen geometry with a short-lived last-good fallback. Returns false (row not
        // drawn) only when the read fails AND there is no fresh last-good to reuse, or when the game
        // reports the row hidden (read succeeded) — the latter is dropped at once so a scrolled-off row
        // never ghosts.
        private bool TryResolveRowGeometry(IntPtr addr, in UiElementBaseOffset container,
            Vector2 origin, Vector2 scale, out Vector2 pos, out Vector2 size)
        {
            pos = default;
            size = default;
            if (addr == IntPtr.Zero) return false;
            long key = (long)addr;

            if (this.TryReadUiBase(addr, out var el))
            {
                if ((el.Flags & IsVisibleMask) == 0) { this.lastGoodGeom.Remove(key); return false; }

                // Direct children share the container scale. Only walk the whole
                // parent chain again if the game gives a row its own scale.
                if (el.ScaleIndex == container.ScaleIndex && el.LocalScaleMultiplier == container.LocalScaleMultiplier)
                {
                    var offset = new Vector2(el.RelativePosition.X, el.RelativePosition.Y);
                    if (UiElementBaseFuncs.ShouldModifyPos(el.Flags))
                        offset += new Vector2(container.PositionModifier.X, container.PositionModifier.Y);
                    pos = origin + offset * scale;
                    size = new Vector2(el.UnscaledSize.X, el.UnscaledSize.Y) * scale;
                }
                else if (!PluginUiElementReflection.TryGetAbsoluteRect(addr, out pos, out size))
                {
                    size = default;
                }

                if (size.X > 1f && size.Y > 1f && float.IsFinite(pos.X) && float.IsFinite(pos.Y))
                {
                    this.lastGoodGeom[key] = (pos, size, 0);
                    return true;
                }
                // read OK but geometry invalid (e.g. an ancestor read failed mid-chain) → reuse last-good
            }

            if (this.lastGoodGeom.TryGetValue(key, out var lg) && lg.StaleFrames < MaxStaleGeomFrames)
            {
                pos = lg.Pos;
                size = lg.Size;
                this.lastGoodGeom[key] = (lg.Pos, lg.Size, lg.StaleFrames + 1);
                return true;
            }

            this.lastGoodGeom.Remove(key);
            return false;
        }

        private uint PickColor(double total, double median)
        {
            switch (this.Settings.ColorMode)
            {
                case RewardColorMode.Absolute:
                    if (total >= 5.0) return ColorGreen;
                    if (total < 0.5) return ColorRed;
                    return ColorYellow;
                case RewardColorMode.Relative:
                    if (median <= 0) return ColorWhite;
                    double ratio = total / median;
                    if (ratio >= 1.3) return ColorGreen;
                    if (ratio <= 0.7) return ColorRed;
                    return ColorYellow;
                default:
                    return ColorWhite;
            }
        }

        // Median of the PRICED rows only -- the relative-colour thresholds compare prices, and an unpriced
        // row's Total is 0, which would drag the median down and tint the real prices green.
        private double MedianOf(
            List<(IntPtr Addr, double Total, bool Priced, bool Locked, string Rune, double RuneMult, bool ChainRune)> rows)
        {
            this.monoPriceScratch.Clear();
            foreach (var r in rows) if (r.Priced) this.monoPriceScratch.Add(r.Total);
            return MedianOfDoubles(this.monoPriceScratch);
        }

        private static readonly int UiBaseSize =
            System.Runtime.CompilerServices.Unsafe.SizeOf<UiElementBaseOffset>();
        private readonly byte[] uiBaseBuf = new byte[UiBaseSize];

        private bool TryReadUiBase(IntPtr addr, out UiElementBaseOffset ui)
        {
            ui = default;
            ulong u = (ulong)addr;
            if (u < 0x10000 || u > 0x7FFFFFFFFFFF) return false;
            if (!ReadProcessMemory(this.processHandle, addr, this.uiBaseBuf, (uint)UiBaseSize, out var got)
                || got < UiBaseSize)
                return false;
            ui = System.Runtime.InteropServices.MemoryMarshal.Read<UiElementBaseOffset>(this.uiBaseBuf);
            return true;
        }

        // ── Parsing / formatting ─────────────────────────────────────────

        // The reward label embeds the quantity in a locale-dependent way:
        //   "<name> (<count>)"  — e.g. ru "Деталь доспеха (6)"
        //   "<count>x <name>"   — e.g. ko/en "6x 방어구 장인의 고철" / "6x Armourer's Scrap"
        // We strip whichever form is present so `name` is just the localized reward item name.
        private static void ParseNameAndCount(string raw, out int count, out string name)
        {
            count = 1;
            name = raw?.Trim() ?? string.Empty;
            if (name.Length == 0) return;

            // leading "<N>x " (count first)
            int i = 0;
            while (i < name.Length && char.IsDigit(name[i])) i++;
            if (i > 0 && i < name.Length && (name[i] == 'x' || name[i] == 'X'))
            {
                if (int.TryParse(name.AsSpan(0, i), out var c) && c > 0)
                {
                    count = c;
                    name = name[(i + 1)..].TrimStart();
                    return;
                }
            }

            // trailing "(<N>)" (count last)
            if (name[^1] == ')')
            {
                int open = name.LastIndexOf('(');
                if (open > 0)
                {
                    var inner = name.Substring(open + 1, name.Length - open - 2).Trim();
                    if (int.TryParse(inner, out var c) && c > 0)
                    {
                        count = c;
                        name = name[..open].TrimEnd();
                    }
                }
            }
        }

        // "Metadata/Items/Currency/CurrencyUpgradeMagicToRare2" → "CurrencyUpgradeMagicToRare2"
        // — keeps any trailing digit that encodes the currency tier (Greater / Perfect).
        private static string LastMetaSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            int slash = path.LastIndexOf('/');
            return slash >= 0 ? path[(slash + 1)..] : path;
        }

        // "Art/2DItems/Currency/CurrencyRerollSocketNumbers02.dds" → "CurrencyRerollSocketNumbers02".
        private static string ArtIdFromDdsPath(string path)
        {
            var seg = LastMetaSegment(path);
            int dot = seg.LastIndexOf('.');
            return dot > 0 ? seg[..dot] : seg;
        }

        // Price for a reward, by priority:
        //   0) uncut gems        — handled separately (see below): strictly dds-art + level, where
        //        the level is the metaId's trailing digits ("SkillGemUncut19" → 19). No fall-through.
        //   1) metaId            — exact BaseItemType.Id (Regal tier families: …/…2/…3).
        //   2a) dds-art + level  — for leveled shared-icon currency (Thaumaturgic Flux): the icon is
        //        shared across levels, so we must pin the level (parsed from "…Level<n>"); we do NOT
        //        fall through to the bare dds-art here — it would return some arbitrary level's price.
        //   2b) dds-art          — for non-leveled distinct-icon families (Jeweller's …01/02/03).
        //   3) English name      — from the offline catalog (poe.ninja keys some items, e.g. logbooks,
        //        by NAME, and their metaId/dds miss); language-independent.
        //   4) localized name    — English clients / unmapped.
        private bool TryGetRecipePrice(in Recipe r, out double unit)
        {
            // The shared provider indexes exact English names more precisely than shared-icon art ids.
            // Prefer the catalog name and include the internal id in the same query before art fallbacks.
            if (this.TryPriceByMetaEnglish(r.MetaId, out unit)) return true;

            // Uncut gems (Skill/Support/Spirit) reuse ONE icon per family; the level is the metaId's
            // trailing digits with no "Level" marker. Try dds-art + level first (e.g. "UncutSkillGemBuff"
            // + 19), then fall back to the metaId→English-name path, which is level-SPECIFIC (the catalog
            // name carries "(Level 19)") and language-independent — this rescues the gem when the live
            // dds-art read comes back empty (offset drift) or its art id differs from poe.ninja's. We must
            // NOT fall through to the BARE dds-art key, which holds an arbitrary level's price.
            if (IsUncutGem(r.MetaId))
            {
                int gemLevel = UncutGemLevel(r.MetaId);
                if (gemLevel < 0) { unit = 0; return false; }   // base/quest variant — not tradable
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.pricing.TryGetPriceByArtId(r.DdsArt + gemLevel.ToString(), out unit) && unit > 0)
                    return true;
                unit = 0;
                return false;
            }

            if (!string.IsNullOrEmpty(r.MetaId) && this.pricing.TryGetPriceByArtId(r.MetaId, out unit) && unit > 0)
                return true;

            int level = LevelFromMetaId(r.MetaId);
            if (level >= 0)
            {
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.pricing.TryGetPriceByArtId(r.DdsArt + level.ToString(), out unit) && unit > 0)
                    return true;
            }
            else if (!string.IsNullOrEmpty(r.DdsArt) && this.pricing.TryGetPriceByArtId(r.DdsArt, out unit) && unit > 0)
            {
                return true;
            }

            // English-name fallback: poe.ninja keys some items (notably Expedition logbooks) by display
            // NAME, not metaId/dds. The live panel only gives the LOCALIZED name, so resolve the reward's
            // ENGLISH name from the offline catalog (by metaId) and price by that — language-independent.
            if (this.pricing.TryGetExaltedPrice(r.Name, out unit) && unit > 0)
                return true;
            unit = 0;
            return false;
        }

        // Price by the reward's ENGLISH catalog name resolved from its metaId (BaseItemType.Id last
        // segment). Language-independent and level-specific (the catalog name carries "(Level N)"), so it
        // works on any client. metaIdToEnglish is built from the offline recipe catalog.
        private bool TryPriceByMetaEnglish(string metaId, out double unit)
        {
            unit = 0;
            if (string.IsNullOrEmpty(metaId)) return false;
            this.BuildMetaIdToEnglishIfNeeded();
            return this.metaIdToEnglish.TryGetValue(metaId, out var eng) &&
                   this.pricing.TryGetExaltedPrice(eng, metaId, string.Empty, out unit) && unit > 0;
        }

        // Debug: mirror TryGetRecipePrice's branch order and report which path priced the row (and to what),
        // so a mis-resolution (e.g. an uncut gem priced as a different item) is visible in the debug window.
        private (double price, string branch) TraceRecipePrice(in Recipe r)
        {
            if (this.TryPriceByMetaEnglish(r.MetaId, out var exact))
                return (exact, $"meta+eng [{r.MetaId}]");

            if (IsUncutGem(r.MetaId))
            {
                int lvl = UncutGemLevel(r.MetaId);
                if (lvl < 0) return (0, "uncut base/quest (no level)");
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.pricing.TryGetPriceByArtId(r.DdsArt + lvl, out var u) && u > 0)
                    return (u, $"uncut dds+lvl [{r.DdsArt}{lvl}]");
                return (0, $"uncut MISS lvl={lvl} dds={r.DdsArt}");
            }

            if (!string.IsNullOrEmpty(r.MetaId) && this.pricing.TryGetPriceByArtId(r.MetaId, out var um) && um > 0)
                return (um, $"metaId [{r.MetaId}]");

            int level = LevelFromMetaId(r.MetaId);
            if (level >= 0)
            {
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.pricing.TryGetPriceByArtId(r.DdsArt + level, out var ul) && ul > 0)
                    return (ul, $"dds+lvl [{r.DdsArt}{level}]");
            }
            else if (!string.IsNullOrEmpty(r.DdsArt) && this.pricing.TryGetPriceByArtId(r.DdsArt, out var ud) && ud > 0)
            {
                return (ud, $"dds bare [{r.DdsArt}]");
            }


            if (this.pricing.TryGetExaltedPrice(r.Name, out var un) && un > 0)
                return (un, $"name [{r.Name}]");
            return (0, "none");
        }

        // {metaId (BaseItemType.Id last segment) → English reward name}, from the offline recipe catalog
        // (built once; English names are language-independent). Used as a price fallback for items
        // poe.ninja keys by name. monolithRecipes / LoadMonolithData live in the MonolithRewards partial.
        private Dictionary<string, string> metaIdToEnglish = new(StringComparer.Ordinal);

        private void BuildMetaIdToEnglishIfNeeded()
        {
            if (this.metaIdToEnglish.Count > 0) return;
            if (!this.LoadMonolithData()) return;

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rec in this.monolithRecipes)
            {
                var id = rec?.reward?.id;
                var nm = rec?.reward?.name;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nm)) continue;
                var key = LastMetaSegment(id);
                if (key.Length > 0) map[key] = nm;
            }

            if (map.Count > 0) this.metaIdToEnglish = map;
        }

        // BaseItemType.Id ending in "Level<n>" → n (leveled gem currency, e.g. Thaumaturgic Flux's
        // "CurrencySetKalguuranSkillGemLevel9" → 9), else -1. The literal "Level" guard keeps
        // tier-suffixed ids like "…Socket4" / "…ToRare2" out — those use metaId / dds-art directly.
        private static int LevelFromMetaId(string metaId)
        {
            if (string.IsNullOrEmpty(metaId)) return -1;
            int i = metaId.Length;
            while (i > 0 && char.IsDigit(metaId[i - 1])) i--;
            if (i == metaId.Length) return -1;
            const string marker = "Level";
            if (i < marker.Length || !metaId.AsSpan(i - marker.Length, marker.Length).SequenceEqual(marker))
                return -1;
            return int.TryParse(metaId.AsSpan(i), out var n) ? n : -1;
        }

        // True for the uncut-gem families (Uncut Skill / Support / Spirit gems). Each family shares
        // one .dds icon across all levels; the level is the metaId's trailing digits (NO "Level"
        // marker, so LevelFromMetaId misses them on purpose). Priced strictly as dds-art + level.
        private static bool IsUncutGem(string metaId) =>
            !string.IsNullOrEmpty(metaId) &&
            (metaId.StartsWith("SkillGemUncut", StringComparison.Ordinal)
             || metaId.StartsWith("SupportGemUncut", StringComparison.Ordinal)
             || metaId.StartsWith("ReservationGemUncut", StringComparison.Ordinal));

        // Uncut-gem level = trailing digits of the metaId ("SkillGemUncut19" → 19,
        // "ReservationGemUncut8" → 8). Base/quest variants carry no digit
        // ("SkillGemUncutQuest", "ReservationGemUncut", "SupportGemUncut") → -1 → not tradable.
        private static int UncutGemLevel(string metaId)
        {
            if (string.IsNullOrEmpty(metaId)) return -1;
            int i = metaId.Length;
            while (i > 0 && char.IsDigit(metaId[i - 1])) i--;
            if (i == metaId.Length) return -1;
            return int.TryParse(metaId.AsSpan(i), out var n) ? n : -1;
        }

        private static string FormatExalted(double value)
        {
            // Round by magnitude, then strip trailing zeros but keep at least one decimal for
            // sub-100 values — so a ~1ex reward reads "1,0 ex", not "1,000 ex".
            if (value >= 100) return $"{value:F0} ex";
            int decimals = value >= 1 ? 1 : value >= 0.1 ? 2 : 3;
            double rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            string num = rounded.ToString("0.###");
            var sep = System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            if (!num.Contains(sep)) num += sep + "0";
            return $"{num} ex";
        }

        private static string FormatRelative(DateTime utc)
        {
            var span = DateTime.UtcNow - utc;
            if (span.TotalSeconds < 60) return $"{(int)span.TotalSeconds}s";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m";
            if (span.TotalHours < 24)   return $"{(int)span.TotalHours}h";
            return $"{(int)span.TotalDays}d";
        }

        // ── Memory primitives ────────────────────────────────────────────

        private bool EnsureProcess()
        {
            int pid = (int)Core.Process.Pid;
            if (pid == 0)
            {
                if (this.handlePid != 0) this.ResetHandle();
                return false;
            }

            if (pid == this.handlePid && this.processHandle != IntPtr.Zero) return true;

            this.ResetHandle();
            this.processHandle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
            if (this.processHandle == IntPtr.Zero) return false;
            this.handlePid = pid;
            return true;
        }

        private void ResetHandle()
        {
            if (this.processHandle != IntPtr.Zero)
            {
                CloseHandle(this.processHandle);
                this.processHandle = IntPtr.Zero;
            }

            this.handlePid = 0;
            this.coopPanelRoot = IntPtr.Zero;
            this.coopPanelSearch.Clear();
            this.coopPlayerKey = default;
            this.coopPlayerNextTicks = 0;
            this.lastGoodGeom.Clear();
            this.localizedRewardNameScan?.Dispose();
            this.localizedRewardNameScan = null;
            this.metaToLocalName.Clear();
            this.metaToLocalNextTryUtc = DateTime.MinValue;
        }

        private bool IsUiElementVisible(IntPtr addr)
        {
            return this.TryReadFlags(addr, out var flags) && (flags & IsVisibleMask) != 0;
        }

        private bool TryReadFlags(IntPtr addr, out uint flags)
        {
            flags = 0;
            if (addr == IntPtr.Zero) return false;
            return ReadProcessMemory(this.processHandle, addr + UiElementFlagsOffset, out flags, sizeof(uint), out var read)
                && read == sizeof(uint);
        }

        private IntPtr ReadPtr(IntPtr addr)
        {
            if (addr == IntPtr.Zero) return IntPtr.Zero;
            return ReadProcessMemory(this.processHandle, addr, out IntPtr value, (uint)IntPtr.Size, out var read)
                && read == (nuint)IntPtr.Size ? value : IntPtr.Zero;
        }

        private bool TryReadStdVector(IntPtr addr, out IntPtr first, out IntPtr last)
        {
            first = IntPtr.Zero;
            last = IntPtr.Zero;
            var buf = new byte[16];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return false;
            first = (IntPtr)BitConverter.ToInt64(buf, 0);
            last = (IntPtr)BitConverter.ToInt64(buf, 8);
            if (first == IntPtr.Zero) return false;
            ulong f = (ulong)(long)first;
            if (f < 0x10000 || f > 0x7FFFFFFFFFFFul) return false;
            if ((long)last < (long)first) return false;
            return true;
        }

        // Read the value of a NAMED state from a StateMachine component, RAW (not via GameHelper's StateMachine
        // component, which is refreshed on a slow tier for static "awake" terrain objects like the detonator and
        // so kept a STALE cached value — the bug that broke detonator-pressed detection). Layout: state VALUES are
        // std::vector<long> @ comp+0x160; state NAMES are MSVC std::strings at *(comp+0x158 → +0x10) with stride
        // 0xC0, parallel by index. Returns the matched state's value, or 0 if not found / unreadable.
        //
        // Match by NAME (not index): the detonator's "activated" is the dig-started flag (0 before the press, 1
        // after), while "light_colour" flips 0→1 merely on PLACING a charge — matching "any non-zero state" or a
        // fixed index would false-trigger on placement. Live-verified 0.5.4HF3: [activated,light_colour,3rd] =
        // [0,0,0] idle, [0,1,0] with a charge placed (not detonated), [1,2,1] after detonation.
        private long StateMachineNamedStateValue(IntPtr smComponentAddr, string stateName)
        {
            if (smComponentAddr == IntPtr.Zero) return 0;
            if (!this.TryReadStdVector(smComponentAddr + 0x160, out var first, out var last)) return 0;
            long count = ((long)last - (long)first) / 8;
            if (count <= 0 || count > 256) return 0;

            var valbuf = new byte[count * 8];
            if (!ReadProcessMemory(this.processHandle, first, valbuf, (uint)valbuf.Length, out _)) return 0;

            var p = new byte[8];
            if (!ReadProcessMemory(this.processHandle, smComponentAddr + 0x158, p, 8, out _)) return 0;
            long statesPtr = BitConverter.ToInt64(p, 0);
            if (statesPtr < 0x10000) return 0;
            if (!ReadProcessMemory(this.processHandle, (IntPtr)(statesPtr + 0x10), p, 8, out _)) return 0;
            long namesArr = BitConverter.ToInt64(p, 0);
            if (namesArr < 0x10000) return 0;

            for (int i = 0; i < count; i++)
            {
                if (this.ReadStdStringNarrow((IntPtr)(namesArr + (i * 0xC0))) == stateName)
                    return BitConverter.ToInt64(valbuf, i * 8);
            }

            return 0;
        }

        // MSVC std::string (narrow): chars inline at +0x00 when capacity < 16 (SSO), else buffer ptr @ +0x00;
        // length @ +0x10, capacity @ +0x18.
        private string ReadStdStringNarrow(IntPtr addr)
        {
            var buf = new byte[0x20];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return string.Empty;
            int len = BitConverter.ToInt32(buf, 0x10);
            if (len <= 0 || len > 256) return string.Empty;
            int cap = BitConverter.ToInt32(buf, 0x18);
            if (cap < len) return string.Empty;

            if (cap < 16)
            {
                return Encoding.ASCII.GetString(buf, 0, Math.Min(len, 16));
            }

            long ptr = BitConverter.ToInt64(buf, 0);
            if (ptr < 0x10000 || ptr > 0x7FFFFFFFFFFF) return string.Empty;
            var outBuf = new byte[len];
            if (!ReadProcessMemory(this.processHandle, (IntPtr)ptr, outBuf, (uint)outBuf.Length, out _)) return string.Empty;
            return Encoding.ASCII.GetString(outBuf);
        }

        private string ReadLabelText(IntPtr label)
        {
            var rendered = this.ReadStdWString(label + RenderedTextOffset);
            return rendered.Length != 0 ? rendered : this.ReadStdWString(label + NameWStringOffset);
        }

        // MSVC std::wstring: buffer ptr at +0x00 (or 8 chars inline if cap < 8), length at +0x10, capacity at +0x18.
        private string ReadStdWString(IntPtr addr)
        {
            var buf = new byte[0x20];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return string.Empty;

            int len = BitConverter.ToInt32(buf, 0x10);
            if (len <= 0 || len > 256) return string.Empty;
            int cap = BitConverter.ToInt32(buf, 0x18);
            if (cap < len) return string.Empty;

            if (cap < 8)
            {
                int byteLen = Math.Min(len * 2, 16);
                return Encoding.Unicode.GetString(buf, 0, byteLen);
            }

            long ptr = BitConverter.ToInt64(buf, 0);
            if (ptr < 0x10000 || ptr > 0x7FFFFFFFFFFF) return string.Empty;
            var outBuf = new byte[len * 2];
            if (!ReadProcessMemory(this.processHandle, (IntPtr)ptr, outBuf, (uint)outBuf.Length, out _)) return string.Empty;
            return Encoding.Unicode.GetString(outBuf);
        }

        // ── P/Invoke ─────────────────────────────────────────────────────

        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint dwSize, out int lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, out uint value, uint size, out nuint read);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, out IntPtr value, uint size, out nuint read);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        // RowAddress: the visible row UiElement (for overlay placement).
        // MetaId: BaseItemType.Id last segment (primary price key).
        // DdsArt: .dds art filename = poe.ninja image-id (fallback price key).
        // Name: localized reward name — kept only as an English-client price fallback, never shown.
        private readonly record struct Recipe(int Count, IntPtr RowAddress, string MetaId, string DdsArt, string Name, string Id);

        // ── Local co-op ───────────────────────────────────────────────────

        // PoE2's couch co-op runs both players on ONE client sharing ONE camera (it is not split
        // screen), so the camera stops following the local player alone and an overlay anchored on
        // them is offset by half the gap between the two. Detection mirrors Radar's shipped
        // implementation exactly, so both plugins agree about when co-op is on.
        //
        // The midpoint itself is INHERITED EMPIRICAL knowledge, not a documented rule: upstream's
        // author tested it (Radar's own tooltip says "midpoint of P1 and P2"). What GGG actually
        // documents is only that the camera zooms out as the players separate, up to a cap past
        // which a player can leave the frame. If labels drift in co-op, re-derive this first.
        //
        // Share one lookup across overlays. Track the second player by key and
        // throttle discovery so solo controller users don't scan every frame.
        private void UpdateCoopState()
        {
            this.coopActive = false;
            this.coopOtherKnown = false;

            if (this.Settings.AutoDetectCoopMode && !Core.GHSettings.EnableControllerMode) return;

            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area?.Player == null || !area.Player.TryGetComponent<Render>(out var playerRender))
                return;

            if (!area.AwakeEntities.TryGetValue(this.coopPlayerKey, out var playerOther) ||
                !playerOther.IsValid || playerOther.EntitySubtype != EntitySubtypes.PlayerOther)
            {
                playerOther = null;
                if (Environment.TickCount64 >= this.coopPlayerNextTicks)
                {
                    this.coopPlayerNextTicks = Environment.TickCount64 + CoopSearchIntervalMs;
                    foreach (var pair in area.AwakeEntities)
                    {
                        if (!pair.Value.IsValid || pair.Value.EntitySubtype != EntitySubtypes.PlayerOther) continue;
                        this.coopPlayerKey = pair.Key;
                        playerOther = pair.Value;
                        break;
                    }
                }
            }

            if (!this.IsLocalCoopActive(playerRender, playerOther != null))
                return;

            this.coopActive = true;
            if (playerOther != null && playerOther.TryGetComponent<Render>(out var otherRender))
            {
                this.coopOtherPos = new Vector2(otherRender.GridPosition.X, otherRender.GridPosition.Y);
                this.coopOtherHeight = otherRender.TerrainHeight;
                this.coopOtherKnown = true;
            }
        }

        // Verbatim from Radar: local co-op needs controller mode and a second player, and shows
        // itself by the local player NOT sitting at the centre of the screen the way they always do
        // in single player.
        private bool IsLocalCoopActive(Render playerRender, bool hasOtherPlayer)
        {
            if (!this.Settings.AutoDetectCoopMode)
                return this.Settings.EnableCoopMode;

            if (!hasOtherPlayer)
                return false;

            var worldData = Core.States.InGameStateObject.CurrentWorldInstance;
            if (worldData == null || worldData.Address == IntPtr.Zero)
                return false;

            var screenPos = worldData.WorldToScreen(playerRender.WorldPosition, playerRender.TerrainHeight);
            if (screenPos == Vector2.Zero)
                return false;

            var screenCenter = new Vector2(
                Core.Process.WindowArea.Width / 2f,
                Core.Process.WindowArea.Height / 2f);
            return Vector2.Distance(screenPos, screenCenter) > CoopOffCentrePx;
        }

        // Where the large-map overlays should project from: the local player, or the midpoint of both
        // players while local co-op is active. False when there is no player to read at all.
        private bool GetTrackingPosAndHeight(out Vector2 trackingPos, out float trackingHeight)
        {
            trackingPos = Vector2.Zero;
            trackingHeight = 0f;

            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area?.Player == null || !area.Player.TryGetComponent<Render>(out var playerRender))
                return false;

            trackingPos = new Vector2(playerRender.GridPosition.X, playerRender.GridPosition.Y);
            trackingHeight = playerRender.TerrainHeight;

            if (this.coopActive && this.coopOtherKnown)
            {
                trackingPos = (trackingPos + this.coopOtherPos) / 2f;
                trackingHeight = (trackingHeight + this.coopOtherHeight) / 2f;
            }

            return true;
        }
    }
}
