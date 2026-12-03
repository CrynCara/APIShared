using ApiCompatibility;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Core.Tests;

[TestClass]
public sealed class UnitHudCategoryLayoutTests
{
    // Execute the production renderer, selection recovery and click handlers against
    // managed game/Noesis boundaries and a selected-entry provider. The fixture cannot
    // verify native selection capture, XAML layout or hit testing.
    private static readonly Lazy<Action<string>> Run = new(CompileFixture);

    [TestMethod]
    [DataRow("lord-first")]
    [DataRow("troop-lord-troop")]
    [DataRow("mixed")]
    [DataRow("pages")]
    public void CategoryHeightDoesNotDependOnPreviousSlotOccupant(string scenario) => Run.Value(scenario);

    [TestMethod]
    [DataRow("navigation")]
    [DataRow("shrink")]
    [DataRow("inactive")]
    [DataRow("activation")]
    [DataRow("early-failure")]
    [DataRow("late-failure")]
    [DataRow("reentrant")]
    public void CategoryPagingKeepsTheRequestedPageAcrossVanilla(string scenario) => Run.Value(scenario);

    [TestMethod]
    [DataRow("custom-incomplete")]
    [DataRow("stock-incomplete")]
    [DataRow("custom-no-matches")]
    [DataRow("stock-no-matches")]
    [DataRow("custom-left")]
    [DataRow("custom-right")]
    [DataRow("custom-only-left")]
    [DataRow("custom-only-right")]
    [DataRow("custom-middle")]
    [DataRow("stock-left")]
    [DataRow("stock-right")]
    public void CategoryClicksSendOnlyTheUnitsToDeselect(string scenario) => Run.Value(scenario);

    [TestMethod]
    [DataRow("selection-unavailable")]
    [DataRow("successive-unreadable-units")]
    [DataRow("duplicate-selection")]
    [DataRow("selection-changes-during-render")]
    public void GroupingRecoversWhenSelectionBecomesReadable(string scenario) => Run.Value(scenario);

    private static Action<string> CompileFixture()
    {
        string root = ApiBaselineFiles.RepositoryRoot();
        var source = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root,
            "src", "Presentation", "UnitHud", "UnitHudPresentationService.Categories.cs")));
        var renderer = source.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "RenderTroopCategories");
        var hooks = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root,
            "src", "Presentation", "UnitHud", "UnitHudPresentationService.Hooks.cs")));
        var hook = hooks.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "SetupTroopsHook");
        var customClick = source.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "OnCategoryMouseDown");
        var stockClick = hooks.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "HandleCategoryClick");
        var selection = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root,
            "src", "Presentation", "UnitHud", "UnitHudPresentationService.TroopSelection.cs")));
        var selectionMethods = selection.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText is "ApplyTroopGroupSelection" or "HasRenderedTroopSelectionChanged" or
                "RememberRenderedTroopSelection" || m.Identifier.ValueText == "TryCaptureSelectedUnits" &&
                m.ParameterList.Parameters.Count != 1);
        var tree = CSharpSyntaxTree.ParseText(Fixture.Replace("/* RENDERER */", renderer.ToFullString())
            .Replace("/* HOOK */", hook.ToFullString())
            .Replace("/* CUSTOM_CLICK */", customClick.ToFullString())
            .Replace("/* STOCK_CLICK */", stockClick.ToFullString())
            .Replace("/* SELECTION */", string.Join(Environment.NewLine, selectionMethods.Select(m => m.ToFullString()))));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("HudLayoutFixture", new[] { tree }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.IsTrue(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return Assembly.Load(output.ToArray()).GetType("HudFixture")!.GetMethod("Run")!
            .CreateDelegate<Action<string>>();
    }

    private const string Fixture = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Reflection;
        using CategoryRegistration = Category;
        public sealed class TranslateTransform { public float X, Y; }
        public enum Visibility { Visible, Collapsed }
        public enum UnitHudSurface { TroopSelection }
        public enum UnitHudTextKind { DisplayName }
        public enum MouseButton { Left, Right, Middle }
        public enum UnitHudMouseButton { Left, Right, Middle }
        public sealed class MouseButtonEventArgs { public MouseButton ChangedButton; public bool Handled; }
        public sealed class MainViewModel { public int getChimpEnum(string name) => int.Parse(name); }
        public sealed class ImageSource { }
        public sealed class Grid { public TranslateTransform RenderTransform; public Visibility Visibility; }
        public sealed class Button { public string Tag; public object ToolTip; public bool IsMouseOver; }
        public sealed class Definition { public object Tint; }
        public sealed class Category { public string Key = "lord"; public Definition Definition = new Definition(); }
        public sealed class UnitHudUnitSnapshot { public int GameId, VanillaType; public bool Claimed; }
        public sealed class LocalSelectionSnapshot {
            readonly (int UnitId, int UnitType)[] units;
            public LocalSelectionSnapshot(params (int UnitId, int UnitType)[] units) { this.units = units; }
            public int Count => units.Length;
            public (int UnitId, int UnitType) this[int index] => units[index];
        }
        public sealed class UnitHudCategorySnapshot { }
        public sealed class UnitHudInteractionContext {
            public UnitHudInteractionContext(UnitHudMouseButton button, UnitHudCategorySnapshot category) { }
        }
        public sealed class UnitHudSlotSnapshot {
            public int Slot, Type; public UnitHudCategorySnapshot Category;
            public UnitHudSlotSnapshot(int slot, int type, UnitHudCategorySnapshot category) { Slot = slot; Type = type; Category = category; }
        }
        public sealed class DisplayEntry {
            public int VanillaType, Count = 1;
            public Category Category;
            public List<UnitHudUnitSnapshot> Units = new List<UnitHudUnitSnapshot>();
        }
        public sealed class HUD_Troops {
            public int[] Counts = new int[89];
            public TranslateTransform[] Positions = Enumerable.Range(0, 8).Select(i => new TranslateTransform { X = i * 52 - 181 }).ToArray();
            public int Page, Pages, TypeCount;
            public int[] Numbers = new int[8];
            public void HideAllSelectedTroops() { }
            public void HideAllSelectedTroopsNumbers() { Array.Clear(Numbers, 0, Numbers.Length); }
            // Managed Vanilla boundary: ordinary troop portraits request -13.
            public int SetSelectedTroopVisible(int type) => -13;
            public void SetSelectedTroopPosition(int type, int slot) { }
            public void ShowSelectedTroopsNumber(int slot, int count) { Numbers[slot] = count; }
        }
        public sealed class HudWorkBuffers {
            public List<UnitHudUnitSnapshot> Selected = new List<UnitHudUnitSnapshot>();
            public HashSet<int> Seen = new HashSet<int>();
            public List<UnitHudSlotSnapshot> Slots = new List<UnitHudSlotSnapshot>();
            public void Clear() { Selected.Clear(); Seen.Clear(); Slots.Clear(); }
        }
        public sealed class HudFixture {
            const int TroopSlotCount = 8;
            static FieldInfo Field(string name) => typeof(HUD_Troops).GetField(name);
            static readonly FieldInfo SelectedCountsField = Field("Counts"), TroopPositionsField = Field("Positions"),
                PagesField = Field("Pages"), CurrentPageField = Field("Page"), SelectedTypeCountField = Field("TypeCount");
            readonly object sync = new object();
            readonly Stack<HudWorkBuffers> hudBufferPool = new Stack<HudWorkBuffers>();
            readonly List<UnitHudSlotSnapshot> visibleSlots = new List<UnitHudSlotSnapshot>();
            readonly Grid[] categoryHosts = Enumerable.Range(0, 8).Select(_ => new Grid()).ToArray();
            readonly Button[] categoryButtons = Enumerable.Range(0, 8).Select(_ => new Button()).ToArray();
            readonly object[] categoryTints = new object[8];
            List<DisplayEntry> entries;
            Action<HUD_Troops> setupTroopsOriginal;
            bool categoriesActive = true, failEarly, failLate;
            int originalCalls, failures, renderCalls;
            bool hasRenderedTroopSelection, selectionDrivenEntries;
            int unreadableTroopSelectionIndex = -1;
            LocalSelectionSnapshot lastRenderedTroopSelection;
            [ThreadStatic] static LocalSelectionSnapshot rawSelection;
            [ThreadStatic] static Dictionary<int, int> liveTypes;
            [ThreadStatic] static int liveReads, recoveryProbes;
            Action onBuildEntries;
            bool HasCategories(UnitHudSurface surface) => categoriesActive;
            void LogCallbackFailure(string area, Exception error) { failures++; }
            HudWorkBuffers RentHudBuffers() => hudBufferPool.Count == 0 ? new HudWorkBuffers() : hudBufferPool.Pop();
            void EnsureCategoryButtons(HUD_Troops panel) { renderCalls++; if (failEarly) throw new Exception("Missing HUD host"); }
            List<DisplayEntry> BuildEntries(List<UnitHudUnitSnapshot> selected, int[] counts, bool complete, UnitHudSurface surface, HudWorkBuffers buffers) {
                onBuildEntries?.Invoke();
                if (!selectionDrivenEntries) return entries;
                var rows = new List<DisplayEntry>();
                if (!complete) rows.Add(new DisplayEntry { VanillaType = 7, Count = counts[7] });
                if (selected.Count != 0) rows.Add(new DisplayEntry { Category = group, Count = selected.Count, Units = selected });
                return rows;
            }
            void HideCategoryButtons() { foreach (var host in categoryHosts) host.Visibility = Visibility.Collapsed; }
            void SetPageButtons(HUD_Troops panel, int page, int pages) { }
            string ResolveText(Category category, UnitHudTextKind kind) => "Lord";
            void ShowTroopHover(Button button, string text) { }
            ImageSource ResolveCategoryImage(Category category, UnitHudSurface surface, HUD_Troops panel) => null;
            void ApplyTroopButtonImages(Button button, Category category, HUD_Troops panel, ImageSource source) { }
            void ApplyTint(object tint, object definition, ImageSource source) { if (failLate) throw new Exception("Noesis boundary failure"); }
            UnitHudCategorySnapshot Snapshot(Category category, List<UnitHudUnitSnapshot> units) => new UnitHudCategorySnapshot();
            /* RENDERER */
            /* HOOK */
            /* CUSTOM_CLICK */
            /* STOCK_CLICK */
            /* SELECTION */

            static bool TryGetTroopSelection(out LocalSelectionSnapshot selection) {
                selection = rawSelection;
                return selection != null;
            }
            static bool TryCapture(int id, out UnitHudUnitSnapshot snapshot) {
                liveReads++;
                snapshot = liveTypes.TryGetValue(id, out int type) ? new UnitHudUnitSnapshot { GameId = id, VanillaType = type } : null;
                return snapshot != null;
            }
            static bool IsCurrentTroopSelectionUnit(int id, int type) {
                recoveryProbes++;
                return liveTypes.TryGetValue(id, out int liveType) && liveType == type;
            }

            readonly Category group = new Category();
            readonly Queue<(bool Complete, UnitHudUnitSnapshot[] Units)> clickReadbacks = new();
            readonly List<int[]> selectionCommands = new();
            int interactions;
            static class EngineInterface {
                [ThreadStatic] public static Action<int[]> Dispatch;
                public static void TroopSelectionChanged(int[] idsToDeselect) => Dispatch(idsToDeselect);
            }
            Category GetCategory(string key) => key == group.Key ? group : null;
            bool HasDerivedCategory(int type) => type == 7;
            bool IsClaimed(UnitHudUnitSnapshot unit, UnitHudSurface surface) => unit.Claimed;
            Category Classify(UnitHudUnitSnapshot unit, UnitHudSurface surface) => unit.Claimed ? group : null;
            void NotifyInteraction(UnitHudInteractionContext context) { interactions++; }
            void leftClickOriginal(MainViewModel self, object parameter) => throw new Exception("Ran stock left-click");
            void rightClickOriginal(MainViewModel self, object parameter) => throw new Exception("Ran stock right-click");
            bool TryCaptureSelectedUnits(out List<UnitHudUnitSnapshot> selected) {
                var readback = clickReadbacks.Dequeue();
                selected = readback.Units.ToList();
                return readback.Complete;
            }

            void Click(string scenario) {
                var custom = new UnitHudUnitSnapshot { GameId = 12, VanillaType = 7, Claimed = true };
                var stock = new UnitHudUnitSnapshot { GameId = 24, VanillaType = 7 };
                bool complete = !scenario.EndsWith("-incomplete", StringComparison.Ordinal);
                bool stockClick = scenario.StartsWith("stock-", StringComparison.Ordinal);
                var current = scenario switch {
                    "stock-incomplete" or "custom-no-matches" => new[] { stock },
                    "stock-no-matches" or "custom-only-left" or "custom-only-right" => new[] { custom },
                    _ => new[] { custom, stock }
                };
                EngineInterface.Dispatch = selectionCommands.Add;
                try {
                    if (stockClick) {
                        bool[] directions = scenario is "stock-incomplete" or "stock-no-matches" ?
                            new[] { true, false } : new[] { scenario == "stock-left" };
                        foreach (bool left in directions) {
                            clickReadbacks.Enqueue((complete, current));
                            HandleCategoryClick(new MainViewModel(), "7", left);
                        }
                    } else {
                        var button = new Button { Tag = group.Key };
                        var directions = scenario switch {
                            "custom-incomplete" => Enum.GetValues<MouseButton>(),
                            "custom-left" or "custom-only-left" => new[] { MouseButton.Left },
                            "custom-middle" => new[] { MouseButton.Middle },
                            _ => new[] { MouseButton.Right }
                        };
                        foreach (var mouse in directions) {
                            clickReadbacks.Enqueue((complete, current));
                            var args = new MouseButtonEventArgs { ChangedButton = mouse };
                            OnCategoryMouseDown(button, args);
                            Check(args.Handled, "Custom button passed its click to another handler");
                        }
                    }
                } finally {
                    EngineInterface.Dispatch = null;
                }
                Check(clickReadbacks.Count == 0, "The click did not read the selection");
                int? expected = scenario switch {
                    "custom-right" or "custom-only-right" or "stock-left" => custom.GameId,
                    "custom-left" or "stock-right" => stock.GameId,
                    _ => null
                };
                if (expected.HasValue)
                    Check(selectionCommands.Count == 1 && selectionCommands[0].SequenceEqual(new[] { expected.Value }),
                        "Click submitted the wrong IDs to the native deselection command");
                else
                    Check(selectionCommands.Count == 0, "The click should require no native selection command");
                Check(interactions == (complete && !stockClick && scenario != "custom-no-matches" ? 1 : 0),
                    "Unexpected number of category interactions");
            }

            void RecoverSelection(HUD_Troops panel, string scenario) {
                selectionDrivenEntries = true;
                panel.Counts[7] = 3;
                var selected = new LocalSelectionSnapshot((12, 7), (24, 7), (36, 7));
                liveTypes = new Dictionary<int, int> { [12] = 7, [36] = 6 };
                rawSelection = selected;
                liveReads = recoveryProbes = 0;
                try {
                    switch (scenario) {
                        case "selection-unavailable":
                            rawSelection = null;
                            RenderTroopCategories(panel, 0);
                            Check(visibleSlots.Count == 1 && visibleSlots[0].Category == null && liveReads == 0,
                                "Unavailable selection did not fall back to Vanilla");
                            Check(!HasRenderedTroopSelectionChanged(), "Unavailable selection triggered a redraw");
                            rawSelection = selected;
                            liveTypes[24] = liveTypes[36] = 7;
                            Check(HasRenderedTroopSelectionChanged(), "Available selection did not trigger a redraw");
                            break;
                        case "successive-unreadable-units":
                            RenderTroopCategories(panel, 0);
                            Check(visibleSlots.Count == 2 && panel.Numbers[1] == 1, "First unreadable unit did not leave a prefix");
                            Check(!HasRenderedTroopSelectionChanged(), "An unreadable live unit triggered a redraw");
                            liveTypes[24] = 7;
                            Check(HasRenderedTroopSelectionChanged(), "Recovered live unit did not trigger a redraw");
                            Check(recoveryProbes == 2 && liveReads == 2, "Waiting scanned more than the first unreadable unit");
                            RenderTroopCategories(panel, 0);
                            Check(visibleSlots.Count == 2 && panel.Numbers[1] == 2, "Retry did not find the next unreadable unit");
                            Check(!HasRenderedTroopSelectionChanged(), "Wrong live unit type triggered a redraw");
                            liveTypes[36] = 7;
                            Check(HasRenderedTroopSelectionChanged(), "Corrected live unit type did not trigger a redraw");
                            break;
                        case "duplicate-selection":
                            rawSelection = new LocalSelectionSnapshot((12, 7), (12, 7), (36, 7));
                            RenderTroopCategories(panel, 0);
                            Check(!HasRenderedTroopSelectionChanged() && recoveryProbes == 0 && liveReads == 1,
                                "Duplicate selection repeatedly probed a live unit");
                            rawSelection = selected;
                            liveTypes[24] = liveTypes[36] = 7;
                            Check(HasRenderedTroopSelectionChanged(), "Replacement selection did not trigger a redraw");
                            break;
                        case "selection-changes-during-render":
                            liveTypes[24] = liveTypes[36] = 7;
                            rawSelection = new LocalSelectionSnapshot((12, 7));
                            onBuildEntries = () => rawSelection = selected;
                            RenderTroopCategories(panel, 0);
                            onBuildEntries = null;
                            Check(visibleSlots.Count == 1 && panel.Numbers[0] == 1, "Renderer lost its captured selection");
                            Check(HasRenderedTroopSelectionChanged(), "A later read replaced the rendered selection");
                            break;
                    }
                    RenderTroopCategories(panel, 0);
                    Check(visibleSlots.Count == 1 && visibleSlots[0].Category != null && panel.Numbers[0] == 3,
                        "Fully readable selection did not replace the partial grouping");
                    int probes = recoveryProbes;
                    Check(!HasRenderedTroopSelectionChanged() && recoveryProbes == probes,
                        "Stable complete selection read live units again");
                } finally {
                    rawSelection = null;
                    liveTypes = null;
                }
            }

            void Draw(HUD_Troops panel, params bool[] categories) {
                entries = categories.Select(category => new DisplayEntry { Category = category ? new Category() : null }).ToList();
                float[] horizontal = panel.Positions.Select(p => p.X).ToArray();
                RenderTroopCategories(panel, panel.Page);
                for (int slot = 0; slot < visibleSlots.Count; slot++) {
                    bool category = categories[panel.Page * 8 + slot];
                    Check(panel.Positions[slot].X == horizontal[slot], "Horizontal slot position changed");
                    Check(panel.Positions[slot].Y == (category ? 0 : -13), "Wrong vertical position in slot " + slot);
                    Check(panel.Numbers[slot] == 1, "Selection count changed");
                    if (category) {
                        Check(ReferenceEquals(categoryHosts[slot].RenderTransform, panel.Positions[slot]), "Host lost its slot transform");
                        Check(categoryHosts[slot].Visibility == Visibility.Visible, "Category hidden");
                    } else Check(categoryHosts[slot].Visibility == Visibility.Collapsed, "Stale category visible");
                }
            }

            // Model the verified Vanilla count/clamp boundary, not the fixed policy: its
            // thresholds are 9/18/27 and it ignores category-only entries. Execute the
            // actual production hook and renderer around it. Prefix ordering here models
            // both nesting positions; it is not an installed Harmony/MonoMod integration test.
            void Refresh(HUD_Troops panel, int normalTypes, bool[] categories, bool reset,
                bool prefixOutside, Action<HUD_Troops> duringOriginal = null) {
                entries = categories.Select((category, index) => new DisplayEntry {
                    VanillaType = index, Category = category ? new Category() : null }).ToList();
                setupTroopsOriginal = p => {
                    originalCalls++;
                    if (reset && !prefixOutside) p.Pages = 1;
                    p.Counts = new int[89];
                    for (int i = 0; i < normalTypes; i++) p.Counts[i] = 1;
                    if (normalTypes >= 9) p.Pages = 2;
                    if (normalTypes >= 18) p.Pages = 3;
                    if (normalTypes >= 27) p.Pages = 4;
                    if (p.Page >= p.Pages) p.Page = p.Pages - 1;
                    duringOriginal?.Invoke(p);
                };
                if (reset && prefixOutside) panel.Pages = 1;
                int before = originalCalls;
                SetupTroopsHook(panel);
                Check(originalCalls == before + 1, "Original must run exactly once");
            }

            void Paging(string scenario, HUD_Troops panel) {
                var nine = Enumerable.Repeat(false, 8).Concat(new[] { true }).ToArray();
                if (scenario == "navigation") {
                    foreach (bool outside in new[] { false, true })
                    foreach (int normals in new[] { 8, 16, 17 }) {
                        var rows = normals == 17 ? Enumerable.Repeat(false, 17).ToArray() :
                            Enumerable.Repeat(false, normals).Concat(new[] { true }).ToArray();
                        panel.Page = 0; panel.Pages = 1;
                        Refresh(panel, normals, rows, true, outside);
                        int pages = (rows.Length + 7) / 8;
                        for (int page = 1; page < pages; page++) {
                            panel.Page++;
                            Refresh(panel, normals, rows, true, outside);
                            Check(panel.Page == page && panel.Pages == pages, "Forward navigation lost requested page");
                            Check(visibleSlots.Count == Math.Min(8, rows.Length - page * 8), "Wrong visible page size");
                            Check(visibleSlots[0].Category != null || visibleSlots[0].Type == page * 8, "Wrong page slice");
                        }
                        for (int page = pages - 2; page >= 0; page--) {
                            panel.Page--;
                            Refresh(panel, normals, rows, true, outside);
                            Check(panel.Page == page, "Backward navigation changed page");
                        }
                    }
                } else if (scenario == "shrink") {
                    panel.Page = 2; panel.Pages = 3;
                    Refresh(panel, 3, new[] { false, false, false }, true, false);
                    Check(panel.Page == 0 && panel.Pages == 1 && visibleSlots.Count == 3, "Shrinking selection left an invalid page");
                } else if (scenario == "inactive") {
                    categoriesActive = false; panel.Page = 2; panel.Pages = 3;
                    Refresh(panel, 17, Array.Empty<bool>(), true, false);
                    Check(panel.Page == 1 && panel.Pages == 2 && renderCalls == 0, "Inactive path changed Vanilla");
                } else if (scenario == "activation") {
                    categoriesActive = false; panel.Page = 1; panel.Pages = 2;
                    Refresh(panel, 8, nine, true, false, _ => categoriesActive = true);
                    Check(panel.Page == 0 && panel.Pages == 2, "Late activation must use the post-original page");
                    panel.Page = 1;
                    int rendered = renderCalls;
                    Refresh(panel, 8, nine, true, false, _ => categoriesActive = false);
                    Check(panel.Page == 0 && panel.Pages == 1 && renderCalls == rendered, "Deactivation did not retain original result");
                } else if (scenario == "early-failure" || scenario == "late-failure") {
                    failEarly = scenario == "early-failure"; failLate = !failEarly;
                    panel.Page = 1; panel.Pages = 2;
                    Refresh(panel, 8, nine, true, false);
                    Check(failures == 1 && visibleSlots.Count == 0, "Render failure escaped isolation");
                    Check(categoryHosts.All(host => host.Visibility == Visibility.Collapsed), "Failed category controls remained visible");
                    Check(hudBufferPool.Count == 1, "Failure leaked render buffers");
                    // Early failure must keep Vanilla's page, not restore the requested one.
                    // Late failures retain the existing partial-render semantics after fields are written.
                    Check(panel.Page == (failEarly ? 0 : 1), "Unexpected failure-path page state");
                    failEarly = failLate = false; panel.Page = 1;
                    Refresh(panel, 8, nine, true, false);
                    Check(panel.Page == 1 && visibleSlots.Count == 1 && hudBufferPool.Count == 1, "Renderer did not recover with its reused buffer");
                } else if (scenario == "reentrant") {
                    entries = Enumerable.Repeat(false, 17).Select((_, index) => new DisplayEntry { VanillaType = index }).ToList();
                    panel.Page = 2; panel.Pages = 3;
                    var nested = new HUD_Troops { Page = 1, Pages = 3 };
                    bool entering = false;
                    setupTroopsOriginal = p => {
                        originalCalls++; p.Pages = 1; p.Page = 0;
                        if (!entering) { entering = true; SetupTroopsHook(nested); }
                    };
                    SetupTroopsHook(panel);
                    Check(originalCalls == 2 && nested.Page == 1 && panel.Page == 2,
                        "Nested calls must keep independent local page requests");
                    Check(hudBufferPool.Count == 1, "Nested original calls leaked buffers");
                } else throw new Exception("Unknown paging scenario");
            }
            static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
            public static void Run(string scenario) {
                var fixture = new HudFixture(); var panel = new HUD_Troops();
                switch (scenario) {
                    case "lord-first": fixture.Draw(panel, true); break;
                    case "troop-lord-troop":
                        fixture.Draw(panel, false); fixture.Draw(panel, true); fixture.Draw(panel, false); fixture.Draw(panel, true); break;
                    case "mixed":
                        fixture.Draw(panel, false, false, false, false, false, false, false, false);
                        fixture.Draw(panel, false, true, false, true, false, true, false, true);
                        fixture.Draw(panel, true, false, true, false, true, false, true, false); break;
                    case "pages":
                        var categories = new[] { false, false, false, false, false, false, false, false, true, true };
                        fixture.Draw(panel, categories); panel.Page = 1; fixture.Draw(panel, categories);
                        Check(panel.Pages == 2, "Second page lost");
                        panel.Page = 0; fixture.Draw(panel, categories); break;
                    case "custom-incomplete":
                    case "stock-incomplete":
                    case "custom-no-matches":
                    case "stock-no-matches":
                    case "custom-left":
                    case "custom-right":
                    case "custom-only-left":
                    case "custom-only-right":
                    case "custom-middle":
                    case "stock-left":
                    case "stock-right": fixture.Click(scenario); break;
                    case "selection-unavailable":
                    case "successive-unreadable-units":
                    case "duplicate-selection":
                    case "selection-changes-during-render": fixture.RecoverSelection(panel, scenario); break;
                    default: fixture.Paging(scenario, panel); break;
                }
            }
        }
        """;
}
