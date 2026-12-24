using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UniverseCreator.Editor.Inspectors;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Windows
{
    // Task 39.3: author the world library and pin a source alongside the graph canvas.
    internal sealed class VegetationPlantBrowser : EditorWindow
    {
        private const int PageSize = 10;
        private static readonly string[] Categories = { "Trees", "Shrubs", "Grass & detail", "Rocks & props" };
        [SerializeField] private UniverseCreatorObject world;
        [SerializeField] private UCScatterKind kind;
        [SerializeField] private int slot;
        private UnityEditor.Editor authoring;
        private Vector2 scroll;
        private bool waitingForThumbnail;
        private bool inspected;
        private UCVegetationValidation.PrototypeContent content;
        private PlantSourcePreview preview;
        private VegetationPlacementPreview placement;

        /// <summary>Opens the dockable browser for a world, or keeps its current selection when opened without a world.</summary>
        /// <param name="owner">World owning the prototype library, or null to retain the current world.</param>
        /// <param name="category">Optional prototype category to reveal.</param>
        /// <param name="prototypeSlot">Zero-based index within the category, clamped to the current library when drawn.</param>
        internal static void Open(UniverseCreatorObject owner, UCScatterKind? category = null, int prototypeSlot = 0)
        {
            var window = GetWindow<VegetationPlantBrowser>("Plant Browser");
            if (owner != null) window.SetWorld(owner);
            if (category.HasValue && (window.kind != category.Value || window.slot != prototypeSlot))
            {
                window.kind = category.Value;
                window.slot = prototypeSlot;
                window.scroll = Vector2.zero;
                window.ReleasePreview();
            }
            window.minSize = new Vector2(440, 300);
            window.Show();
            window.Repaint();
        }

        private void OnEnable()
        {
            Undo.undoRedoPerformed += Invalidate;
            EditorApplication.projectChanged += Invalidate;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= Invalidate;
            EditorApplication.projectChanged -= Invalidate;
            if (authoring != null) DestroyImmediate(authoring);
            authoring = null;
            ReleasePreview();
            placement?.Clear();
        }

        private void OnInspectorUpdate()
        {
            if (waitingForThumbnail) Repaint();
        }

        private void SetWorld(UniverseCreatorObject owner)
        {
            if (world == owner) return;
            world = owner;
            slot = 0;
            Invalidate();
        }

        private void Invalidate()
        {
            ReleasePreview();
            placement?.Clear();
            Repaint();
        }

        private void ReleasePreview()
        {
            preview?.Dispose();
            preview = null;
            content = null;
            inspected = false;
        }

        private void OnGUI()
        {
            SetWorld((UniverseCreatorObject)EditorGUILayout.ObjectField("World", world, typeof(UniverseCreatorObject), true));
            if (world == null || world.scatterLibrary == null)
            {
                EditorGUILayout.HelpBox("Select a Universe Creator world with a Prototype library.", MessageType.Info);
                return;
            }

            UCScatterKind category = (UCScatterKind)EditorGUILayout.Popup("Category", (int)kind, Categories);
            if (category != kind)
            {
                kind = category;
                slot = 0;
                ReleasePreview();
            }

            if (world.graph == null)
                EditorGUILayout.HelpBox("Assign and build the Main Node Graph before applying vegetation.", MessageType.Info);
            else if (world.TryGetComponent(out UCWorldGraphBindings bindings))
                EditorGUILayout.LabelField(bindings.VegetationStatus, EditorStyles.wordWrappedMiniLabel);
            else
                EditorGUILayout.LabelField("Bind and run the Vegetation Graph to apply planting.", EditorStyles.wordWrappedMiniLabel);

            placement ??= new VegetationPlacementPreview(Repaint);

            ScatterPrototypeLibrary library = world.scatterLibrary;
            int count = Count(library);
            waitingForThumbnail = false;
            if (count == 0)
            {
                ReleasePreview();
                EditorGUILayout.HelpBox("Add a slot for this category in the Vegetation System's Prototype library.", MessageType.Info);
                return;
            }

            slot = Mathf.Clamp(slot, 0, count - 1);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUILayout.VerticalScope(GUILayout.Width(164))) DrawList(library, count);
                using (var section = new EditorGUILayout.ScrollViewScope(scroll))
                {
                    scroll = section.scrollPosition;
                    placement.Draw(world);
                    DrawSelection(library);
                }
            }
        }

        private void DrawList(ScatterPrototypeLibrary library, int count)
        {
            int page = slot / PageSize;
            int first = page * PageSize;
            int end = Mathf.Min(first + PageSize, count);
            for (int i = first; i < end; i++)
            {
                Object source = Source(library, i);
                Rect row = GUILayoutUtility.GetRect(155, 34, GUILayout.ExpandWidth(false));
                if (GUI.Toggle(row, slot == i, GUIContent.none, EditorStyles.miniButton) && slot != i)
                {
                    slot = i;
                    ReleasePreview();
                }
                if (source != null && Event.current.type == EventType.Repaint)
                {
                    Texture thumbnail = source as Texture2D ?? AssetPreview.GetAssetPreview(source);
                    if (thumbnail == null)
                    {
                        waitingForThumbnail |= AssetPreview.IsLoadingAssetPreview(source.GetEntityId());
                        thumbnail = AssetPreview.GetMiniThumbnail(source);
                    }
                    if (thumbnail != null)
                        GUI.DrawTexture(new Rect(row.x + 3, row.y + 2, 30, 30), thumbnail, ScaleMode.ScaleToFit);
                }
                GUI.Label(new Rect(row.x + 37, row.y, row.width - 40, row.height),
                    new GUIContent(source != null ? source.name : "Empty slot " + i, source != null ? source.name : null),
                    EditorStyles.centeredGreyMiniLabel);
            }
            if (count <= PageSize) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(page == 0))
                    if (GUILayout.Button("Previous")) { slot = first - PageSize; ReleasePreview(); }
                using (new EditorGUI.DisabledScope(end == count))
                    if (GUILayout.Button("Next")) { slot = end; ReleasePreview(); }
            }
        }

        private void DrawSelection(ScatterPrototypeLibrary library)
        {
            Object source = Source(library, slot);
            if (!inspected || content.source != source || content.slot != slot)
            {
                ReleasePreview();
                content = UCVegetationValidation.InspectPrototype(source, kind, slot);
                inspected = true;
            }

            if (source is Texture2D billboard)
            {
                DetailPrototypeDef detail = library.details[slot];
                float width = (detail.width.x + detail.width.y) * 0.5f;
                float height = (detail.height.x + detail.height.y) * 0.5f;
                Rect area = GUILayoutUtility.GetRect(160, 200, GUILayout.ExpandWidth(true));
                float scale = Mathf.Min(area.width / Mathf.Max(0.01f, width), area.height / Mathf.Max(0.01f, height));
                Vector2 size = new Vector2(width, height) * scale;
                if (size.x > 0 && size.y > 0)
                    GUI.DrawTexture(new Rect(area.center - size * 0.5f, size), billboard, ScaleMode.StretchToFill, true);
                EditorGUILayout.LabelField($"Billboard mean size {width:F2} × {height:F2} m", EditorStyles.miniLabel);
            }
            else if (source is GameObject prefab)
            {
                preview ??= new PlantSourcePreview(prefab);
                Rect area = GUILayoutUtility.GetRect(160, 240, GUILayout.ExpandWidth(true));
                if (preview.Draw(area)) Repaint();
                EditorGUILayout.LabelField($"Root-local base {content.baseY:F2} m     Native height {content.heightM:F2} m", EditorStyles.miniLabel);
            }

            if (content.invalid && content.notes.Count > 0)
                EditorGUILayout.HelpBox(string.Join("\n", content.notes), source == null ? MessageType.Info : MessageType.Warning);

            // The hosted Inspector edits the same slot and records Undo on the world.
            if (HasDefinition(library))
            {
                UnityEditor.Editor.CreateCachedEditor(world, typeof(UniverseCreatorInspector), ref authoring);
                if (authoring is UniverseCreatorInspector inspector)
                    inspector.DrawSelectedVegetationPrototype(world, kind, slot);
            }
            else
                EditorGUILayout.HelpBox("Initialize this missing entry in the Prototype library.", MessageType.Info);
        }

        private int Count(ScatterPrototypeLibrary library) => kind switch
        {
            UCScatterKind.Tree => library.trees.Count,
            UCScatterKind.Shrub => library.shrubs.Count,
            UCScatterKind.Detail => library.details.Count,
            _ => library.objects.Count
        };

        private Object Source(ScatterPrototypeLibrary library, int i) => kind switch
        {
            UCScatterKind.Tree => library.trees[i]?.prefab,
            UCScatterKind.Shrub => library.shrubs[i]?.prefab,
            UCScatterKind.Detail => library.details[i]?.RenderSource,
            _ => library.objects[i]?.prefab
        };

        private bool HasDefinition(ScatterPrototypeLibrary library) => kind switch
        {
            UCScatterKind.Tree => library.trees[slot] != null,
            UCScatterKind.Shrub => library.shrubs[slot] != null,
            UCScatterKind.Detail => library.details[slot] != null,
            _ => library.objects[slot] != null
        };
    }
}
