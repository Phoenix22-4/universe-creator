// -----------------------------------------------------------------------------
//  Universe Creator - Module 3: The Living World
//  File:    UCEcoEnvelopeDrawer.cs
//  Purpose: V-50 and V-53. THE per-species editor. One foldout, drawn inside the
//           four prototype lists that already exist, showing the prefab, the name,
//           the preset it came from, its weight, its live suitability preview and
//           how many instances it actually placed.
//
//  WHY THERE IS EXACTLY ONE OF THESE
//  ---------------------------------
//  V-50 asks for a per-species foldout and V-53 forbids building it in the
//  vegetation inspector, and both bars can only be true at once if the foldout goes
//  where the prototype lists already are - UniverseCreatorInspector's four library
//  blocks. So this drawer is called from there, the vegetation inspector links to
//  the world object instead of redrawing anything, and there is one place in the UI
//  to author a prototype. Adding a second call site in another inspector would
//  break V-53's bar, not extend it.
//
//  IT OWNS ITS OWN SerializedObject, AND THAT IS A CORRECTNESS REQUIREMENT
//  ---------------------------------------------------------------------
//  UniverseCreatorInspector edits its lists by direct object manipulation - ref
//  t.prefab, Undo.RecordObject, EditorUtility.SetDirty - and never calls
//  serializedObject.Update() or ApplyModifiedProperties(). Reusing that inherited
//  serializedObject here would be silently destructive: it holds a snapshot taken
//  when it was created, so applying it would write those stale values back over
//  every direct edit made since. A SerializedObject constructed here reads the
//  object's current state, so the two editing styles cannot fight.
//
//  It is also constructed ONLY for an open foldout. A closed one draws a title and
//  a count and allocates nothing, which matters because a library can hold dozens
//  of prototypes and an inspector repaints constantly.
//
//  EVERY FIELD IS DRAWN THROUGH SerializedProperty, WHICH IS NOT A STYLE CHOICE
//  ---------------------------------------------------------------------------
//  Three things come free that hand-drawn fields would each have to reimplement:
//  one-step undo, correct prefab-override bolding, and the [Tooltip] and [Header]
//  text already written on EcoEnvelope. The fourth matters most - the envelope is
//  iterated rather than enumerated, so a biological field added to EcoEnvelope
//  tomorrow appears here with no edit to this file. A hand-written field list would
//  silently omit it, and the omission would look like the field not existing.
//
//  THE COUNT COMES FROM THE REGISTRY, NOT FROM COUNTING
//  ---------------------------------------------------
//  The instance count is read from the vegetation manager's registry (V-58). This
//  panel does not walk the scene, does not sum anything, and does not cache a total
//  of its own: a second tally would drift from the first the moment a chunk streamed
//  out while the inspector was closed.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UniverseCreator.Ecology;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Inspectors
{
    /// <summary>
    /// Draws one prototype's ecology envelope as a foldout, with its suitability
    /// preview and its measured instance count.
    /// </summary>
    public static class UCEcoEnvelopeDrawer
    {
        /// <summary>Thumbnail edge, in points.</summary>
        private const float ThumbSize = 46f;

        /// <summary>Width of the instance-count badge, in points.</summary>
        private const float BadgeWidth = 92f;

        /// <summary>
        /// Foldout state, keyed by prototype kind and index. Static so it survives
        /// the inspector being rebuilt, which Unity does on almost every change; a
        /// per-instance field would collapse every foldout as the author typed.
        /// </summary>
        private static readonly HashSet<int> Expanded = new HashSet<int>();

        /// <summary>Cached preset menu. The enum cannot change while the editor runs.</summary>
        private static GUIContent[] presetLabels;
        private static SpeciesPreset[] presetValues;
        // UC-T06-16: cache existing preset metadata once, not during every inspector repaint.
        private static Dictionary<SpeciesPreset, LifeForm> presetForms;

        /// <summary>
        /// Draws the foldout for one prototype.
        /// </summary>
        /// <param name="world">The world that owns the library. Supplies the property
        /// path, the undo target and the relief the altitude curve spans.</param>
        /// <param name="eco">The envelope as a live object, for the preview and the
        /// preset checksum - the physics reads values, not properties.</param>
        /// <param name="source">The prototype's persistent prefab/model or detail billboard texture, or null for an empty thumbnail.</param>
        /// <param name="veg">The world's vegetation manager, resolved once by the
        /// caller. Null is normal and disables the preview and the count.</param>
        public static void Draw(UniverseCreatorObject world, EcoEnvelope eco, UnityEngine.Object source,
                                UCScatterKind kind, int index, UCVegetationSystemManager veg)
        {
            if (world == null || eco == null) return;

            int key = ((int)kind << 20) | Mathf.Max(0, index);
            bool open = Expanded.Contains(key);

            // ---- header row, always drawn ------------------------------------
            EditorGUILayout.BeginHorizontal();

            bool nowOpen = EditorGUILayout.Foldout(open, Title(eco, index, kind), true);

            GUILayout.FlexibleSpace();
            DrawCountBadge(veg, kind, index);

            EditorGUILayout.EndHorizontal();

            if (nowOpen != open)
            {
                if (nowOpen) Expanded.Add(key);
                else Expanded.Remove(key);
            }

            if (!nowOpen) return;

            // ---- open: now the property path is worth building ---------------
            // Scoped and disposed. A SerializedObject holds a native handle, and one
            // per open foldout per repaint would accumulate until a finaliser ran,
            // which on an inspector that repaints continuously is not soon enough.
            using (SerializedObject so = new SerializedObject(world))
                DrawOpen(so, world, eco, source, kind, index, veg);
        }

        /// <summary>
        /// The open foldout's body. Split out so the SerializedObject can be scoped
        /// without indenting every line below inside a using block.
        /// </summary>
        private static void DrawOpen(SerializedObject so, UniverseCreatorObject world,
                                     EcoEnvelope eco, UnityEngine.Object source,
                                     UCScatterKind kind, int index,
                                     UCVegetationSystemManager veg)
        {
            SerializedProperty ecoProp = FindEco(so, kind, index);
            if (ecoProp == null)
            {
                EditorGUILayout.HelpBox(
                    "Could not resolve this prototype's ecology envelope. The library "
                  + "list changed while the inspector was open - reselect the world.",
                    MessageType.Warning);
                return;
            }

            EditorGUI.indentLevel++;

            // ---- identity ----------------------------------------------------
            EditorGUILayout.BeginHorizontal();
            DrawThumbnail(source);

            EditorGUILayout.BeginVertical();
            DrawIfPresent(ecoProp, "displayName");
            DrawPresetRow(world, eco, kind); // UC-T06-16: the picker follows the actual prototype kind.
            DrawIfPresent(ecoProp, "weight");
            DrawIfPresent(ecoProp, "enabled");
            EditorGUILayout.EndVertical();

            EditorGUILayout.EndHorizontal();

            // ---- the preview -------------------------------------------------
            EditorGUILayout.Space(2f);
            DrawPreview(eco, veg, world.maxHeightMeters);

            // ---- the envelope ------------------------------------------------
            EditorGUILayout.Space(2f);
            DrawEnvelopeFields(ecoProp, kind);

            EditorGUI.indentLevel--;
            EditorGUILayout.Space(3f);

            // Applied immediately, while the snapshot this SerializedObject took is
            // still current. Registers its own undo step.
            so.ApplyModifiedProperties();
        }

        /// <summary>
        /// The envelope property for one prototype, or null if the list shifted.
        /// </summary>
        private static SerializedProperty FindEco(SerializedObject so, UCScatterKind kind, int index)
        {
            SerializedProperty lib = so.FindProperty("scatterLibrary");
            if (lib == null) return null;

            SerializedProperty list = lib.FindPropertyRelative(ListName(kind));
            if (list == null || !list.isArray) return null;

            if (index < 0 || index >= list.arraySize) return null;

            return list.GetArrayElementAtIndex(index).FindPropertyRelative("eco");
        }

        /// <summary>
        /// Which serialised list a kind names. The only kind-to-list mapping in the
        /// editor layer, kept here so a fifth list means one edit.
        /// </summary>
        private static string ListName(UCScatterKind kind)
        {
            switch (kind)
            {
                case UCScatterKind.Tree: return "trees";
                case UCScatterKind.Shrub: return "shrubs";
                case UCScatterKind.Detail: return "details";
                default: return "objects";
            }
        }

        // ---------------------------------------------------------------------
        //  Header
        // ---------------------------------------------------------------------

        private static string Title(EcoEnvelope eco, int index, UCScatterKind kind)
        {
            // DEF-4: a rock has a NAME, not a species. "Species 3" on a boulder is the
            // first thing an author reads in the list, and it is what made the whole
            // channel look like it had been mistaken for a plant.
            string fallback = IsDeposit(kind) ? "Material " + index : "Species " + index;

            string name = !string.IsNullOrEmpty(eco.displayName)
                        ? eco.displayName
                        : fallback;

            // Worth seeing without opening the foldout: a disabled species scores
            // zero everywhere and looks like a broken envelope from the outside.
            return eco.enabled ? name : name + "   (disabled)";
        }

        /// <summary>
        /// The measured instance count. A world that has not built has no registry
        /// entry, and saying so beats printing a zero that reads as "placed nothing".
        /// </summary>
        private static void DrawCountBadge(UCVegetationSystemManager veg,
                                          UCScatterKind kind, int index)
        {
            if (veg == null)
            {
                GUILayout.Label("no manager", EditorStyles.miniLabel, GUILayout.Width(BadgeWidth));
                return;
            }

            bool built = veg.RegisteredChunkCount > 0;
            if (!built)
            {
                GUILayout.Label("not built", EditorStyles.miniLabel, GUILayout.Width(BadgeWidth));
                return;
            }

            int count = veg.InstanceCountFor(kind, index);

            // Zero placed in a world that HAS built is the case worth flagging: the
            // species is in the library and absent from the world, which is what the
            // preview below exists to explain.
            GUIStyle style = count == 0 ? EditorStyles.boldLabel : EditorStyles.miniLabel;

            GUILayout.Label(count.ToString("N0") + " placed", style, GUILayout.Width(BadgeWidth));
        }

        private static void DrawThumbnail(UnityEngine.Object source)
        {
            Rect box = GUILayoutUtility.GetRect(ThumbSize, ThumbSize,
                                                GUILayout.Width(ThumbSize),
                                                GUILayout.Height(ThumbSize));

            if (Event.current.type != EventType.Repaint) return;

            if (source == null)
            {
                EditorGUI.DrawRect(box, new Color(0.55f, 0.22f, 0.20f, 0.35f));
                GUI.Label(box, " none", EditorStyles.miniLabel);
                return;
            }

            // The rendered preview once it is ready, the type icon until then.
            // GetAssetPreview builds asynchronously and returns null on the first
            // repaint after a selection change, which would leave a blank hole.
            Texture2D shot = source as Texture2D;
            if (shot == null) shot = AssetPreview.GetAssetPreview(source);
            if (shot == null) shot = AssetPreview.GetMiniThumbnail(source);

            if (shot != null) GUI.DrawTexture(box, shot, ScaleMode.ScaleToFit);
        }

        // ---------------------------------------------------------------------
        //  Preset
        // ---------------------------------------------------------------------

        /// <summary>
        /// The preset the envelope came from, and whether it has been edited since.
        ///
        /// "(modified)" is a checksum over the biological fields only, so changing a
        /// LOD bias does not make a spruce claim to be a modified spruce.
        /// SpeciesPresets owns that decision; this row only reports it.
        /// </summary>
        private static void DrawPresetRow(UniverseCreatorObject world, EcoEnvelope eco, UCScatterKind kind)
        {
            EditorGUILayout.BeginHorizontal();

            EditorGUILayout.LabelField(IsDeposit(kind) ? "Material Preset" : "Species Preset",
                GUILayout.Width(Mathf.Max(40f, EditorGUIUtility.labelWidth - 4f)));

            string label;
            if (string.IsNullOrEmpty(eco.presetName))
            {
                label = "Custom";
            }
            else
            {
                label = SpeciesPresets.IsModified(eco)
                      ? eco.presetName + "   (modified)"
                      : eco.presetName;
            }

            if (EditorGUILayout.DropdownButton(new GUIContent(label), FocusType.Keyboard))
                ShowPresetMenu(world, eco, kind);

            EditorGUILayout.EndHorizontal();
        }

        private static void ShowPresetMenu(UniverseCreatorObject world, EcoEnvelope eco, UCScatterKind kind)
        {
            BuildPresetTable();

            GenericMenu menu = new GenericMenu();

            for (int i = 0; i < presetValues.Length; i++)
            {
                SpeciesPreset preset = presetValues[i];
                if (!IsPresetCompatible(kind, preset)) continue;

                bool on = !string.IsNullOrEmpty(eco.presetName)
                       && eco.presetName == SpeciesPresets.DisplayName(preset);

                menu.AddItem(presetLabels[i], on, ApplyPreset,
                             new PresetApply(world, eco, preset));
            }

            menu.ShowAsContext();
        }

        /// <summary>What one menu entry carries. A class, because GenericMenu passes object.</summary>
        private class PresetApply
        {
            public readonly UniverseCreatorObject world;
            public readonly EcoEnvelope eco;
            public readonly SpeciesPreset preset;

            public PresetApply(UniverseCreatorObject world, EcoEnvelope eco, SpeciesPreset preset)
            {
                this.world = world;
                this.eco = eco;
                this.preset = preset;
            }
        }

        /// <summary>
        /// Applies a preset by direct manipulation, matching how the rest of this
        /// inspector edits. Safe because a menu callback runs after the GUI pass has
        /// ended, so no SerializedObject holds pending edits at this moment.
        /// </summary>
        private static void ApplyPreset(object payload)
        {
            PresetApply a = payload as PresetApply;
            if (a == null || a.eco == null) return;

            if (a.world != null) Undo.RecordObject(a.world, "Apply Species Preset");

            SpeciesPresets.Apply(a.eco, a.preset);

            if (a.world != null) EditorUtility.SetDirty(a.world);
        }

        /// <summary>
        /// Builds the grouped menu once. None is deliberately absent: it applies
        /// nothing, and an envelope detaches from its preset by being edited, which
        /// the "(modified)" marker already reports.
        /// </summary>
        private static void BuildPresetTable()
        {
            if (presetValues != null) return;

            Array raw = Enum.GetValues(typeof(SpeciesPreset));

            List<SpeciesPreset> values = new List<SpeciesPreset>(raw.Length);
            List<GUIContent> labels = new List<GUIContent>(raw.Length);
            presetForms = new Dictionary<SpeciesPreset, LifeForm>(raw.Length);

            for (int i = 0; i < raw.Length; i++)
            {
                SpeciesPreset p = (SpeciesPreset)raw.GetValue(i);
                if (p == SpeciesPreset.None) continue;

                // UC-T06-16: the existing definitions own classification; do not duplicate a preset taxonomy.
                EcoEnvelope definition = new EcoEnvelope();
                if (!SpeciesPresets.Apply(definition, p))
                {
                    Debug.LogWarning("Universe Creator: preset has no usable definition: " + p);
                    continue;
                }
                presetForms.Add(p, definition.lifeForm);

                values.Add(p);
                labels.Add(new GUIContent(
                    ObjectNames.NicifyVariableName(SpeciesPresets.GroupOf(p).ToString())
                    + "/" + SpeciesPresets.DisplayName(p)));
            }

            presetValues = values.ToArray();
            presetLabels = labels.ToArray();
        }

        /// <summary>UC-T06-16: filters built-in preset recommendations by the prototype's placement kind.</summary>
        /// <param name="kind">Tree, shrub, detail or object library; unknown values are rejected.</param>
        /// <param name="preset">Existing preset definition; None and unknown values are rejected.</param>
        /// <returns>True when the preset's life form belongs in this kind's picker.</returns>
        /// <remarks>Editor main thread. Does not modify an authored/custom envelope or restrict its runtime use.</remarks>
        internal static bool IsPresetCompatible(UCScatterKind kind, SpeciesPreset preset)
        {
            BuildPresetTable();
            LifeForm form;
            if (!presetForms.TryGetValue(preset, out form)) return false;
            switch (kind)
            {
                case UCScatterKind.Tree: return form == LifeForm.Tree || form == LifeForm.Palm;
                case UCScatterKind.Shrub: return form == LifeForm.Shrub || form == LifeForm.Succulent;
                case UCScatterKind.Detail:
                    return form == LifeForm.Herb || form == LifeForm.Graminoid || form == LifeForm.Fern
                        || form == LifeForm.Moss || form == LifeForm.Lichen || form == LifeForm.Aquatic;
                case UCScatterKind.Object: return form == LifeForm.Abiotic;
                default: return false;
            }
        }

        // ---------------------------------------------------------------------
        //  Preview
        // ---------------------------------------------------------------------

        private static void DrawPreview(EcoEnvelope eco, UCVegetationSystemManager veg,
                                      float topAltitudeM)
        {
            if (veg == null)
            {
                EditorGUILayout.HelpBox(
                    "The suitability preview needs a Vegetation System on this world, "
                  + "because the curve is drawn at the world's own latitude, lapse rate "
                  + "and climate. Add one to see it.",
                    MessageType.Info);
                return;
            }

            EcoSampleSettings settings = veg.ResolveSettings();
            UCSuitabilityPreview.Draw(eco, in settings, topAltitudeM);
        }

        // ---------------------------------------------------------------------
        //  Envelope fields
        // ---------------------------------------------------------------------

        /// <summary>
        /// DEF-4. The fields a NON-LIVING deposit actually has.
        ///
        /// A rock is not a plant, and the author was blunt about it: *"the rock still has
        /// species … for the rock have no species … props and rock please not same"*. It had
        /// species, a treeline, drought tolerance, a leaf-drop month and a fire response,
        /// because <see cref="DrawEnvelopeFields"/> walks every serialized field on
        /// EcoEnvelope - which is exactly right for a tree and absurd for a stone.
        ///
        /// THE SHARED ENVELOPE IS NOT THE BUG. ScatterPrototypeLibrary's own comment says why
        /// stone carries one: *"Stones and deadfall are not alive, but they are still placed by
        /// process: a talus block belongs below a slope past its angle of repose, and river
        /// cobble belongs where water runs."* And ObjectPrototypeDef.eco's tooltip names the
        /// conditions precisely - *"the slope, flow, salt and altitude conditions that put loose
        /// material here rather than somewhere else."* So the data model stays and only the
        /// PRESENTATION changes. Splitting the schema would break serialization on every
        /// existing world to gain nothing.
        ///
        /// WHY THIS IS AN EXPLICIT LIST AND NOT A FILTER
        /// ---------------------------------------------
        /// The living path iterates on purpose, so a biological field added tomorrow appears
        /// with no edit here. For a deposit that property is the fault, not the feature: a new
        /// biological field must NEVER auto-appear on stone. An allow-list is the only shape
        /// that holds that line, and the gate pins it against the biological groups by name.
        ///
        /// The four groups kept map one-to-one onto that tooltip:
        ///   flow     - the topographic wetness pair from C, and nothing else from C. The rest
        ///              of C is plant physiology: soil moisture, rainfall, aridity, drought.
        ///   salt     - all of D, including tide and submerged depth: intertidal boulders and
        ///              river cobble are real deposits.
        ///   slope    - all of E, altitude and aspect included; a talus fan has an aspect.
        ///   altitude - also E.
        /// plus J (rendering and budget) and K (biome), which are mechanical rather than
        /// biological - a boulder has a collider policy, an LOD bias and a biome it belongs to.
        /// </summary>
        private static readonly HashSet<string> DepositFields = new HashSet<string>
        {
            // C - the flow part only
            "twiOptimum", "twiTolerance",

            // D - shorelines, salt, tide
            "distanceToWaterMinM", "distanceToWaterMaxM", "saltTolerance",
            "tidalZone", "submergedDepthRangeM",

            // E - terrain
            "useAbsoluteAltitude", "minAltitudeM", "maxAltitudeM",
            "slopeOptimumDeg", "slopeToleranceDeg",
            "aspectPreferenceDeg", "aspectStrength",

            // J - rendering and budget
            "instancingPolicy", "colliderPolicy", "billboardStartM",
            "shadowCastDistanceM", "cullDistanceM", "maxPerChunk",
            "lodBias", "detailDensityScale",

            // K - biome
            "allowedBiomes", "perBiomeWeight"
        };

        /// <summary>
        /// Whether this prototype kind is a non-living deposit rather than a plant. Objects
        /// are stones, deadfall and clutter props; the other three channels are vegetation.
        /// </summary>
        public static bool IsDeposit(UCScatterKind kind)
        {
            return kind == UCScatterKind.Object;
        }

        /// <summary>
        /// DEF-4. Whether a deposit's inspector draws this envelope field. Public so a gate can
        /// pin the allow-list without standing up an inspector, and so the list has exactly one
        /// reader - the drawer below calls this too rather than testing the set directly.
        /// </summary>
        public static bool DepositDrawsField(string fieldName)
        {
            return !string.IsNullOrEmpty(fieldName) && DepositFields.Contains(fieldName);
        }

        // UC-T06-16: native detail grids use prototype metre dimensions and seasonal height, never woody allometry or trunk collisions.
        private static readonly HashSet<string> WoodyStructureFields = new HashSet<string> {
            "matureHeightM", "dbhRangeM", "crownAllometryA", "crownAllometryB", "rootPlateRadiusM", "trunkFlexibility", "selfThinningK" };

        /// <summary>Routes shared saved envelope fields to their actual category consumer without converting or clearing hidden values.</summary>
        /// <param name="kind">Tree/shrub, native detail or generic/deposit category.</param>
        /// <param name="fieldName">Exact serialized envelope field name; empty names are hidden.</param>
        /// <returns>Whether the category's existing inspector exposes the field; native details keep habitat/season/appearance controls.</returns>
        internal static bool CategoryDrawsField(UCScatterKind kind, string fieldName)
        {
            if (string.IsNullOrEmpty(fieldName)) return false;
            if (IsDeposit(kind)) return DepositDrawsField(fieldName);
            return kind != UCScatterKind.Detail || !WoodyStructureFields.Contains(fieldName);
        }

        /// <summary>
        /// Every remaining serialised field on the envelope, in declaration order,
        /// with its own tooltips and headers. Iterated rather than listed - see the
        /// file header on why that is the point - EXCEPT for a deposit, where the
        /// iteration is replaced by <see cref="DepositFields"/> (DEF-4).
        /// </summary>
        private static void DrawEnvelopeFields(SerializedProperty ecoProp, UCScatterKind kind)
        {
            bool deposit = IsDeposit(kind);
            if (kind == UCScatterKind.Detail)
                EditorGUILayout.HelpBox("Grass/detail dimensions and coverage are authored above in metres and instances/m². Habitat, shade and seasonal appearance stay here; woody trunk/crown allometry remains saved and hidden.", MessageType.None); // UC-T06-16: explain effective category owners.

            if (deposit)
            {
                EditorGUILayout.HelpBox(
                    "This is loose material, not a plant, so it shows only what decides where a "
                  + "deposit forms: slope and aspect, altitude, water and salt, and how water "
                  + "collects. Climate tolerance, light competition, growth form, fire and the "
                  + "seasons are a plant's business and are hidden here.",
                    MessageType.None);
            }

            SerializedProperty it = ecoProp.Copy();
            SerializedProperty end = ecoProp.GetEndProperty();

            bool enterChildren = true;

            while (it.NextVisible(enterChildren) && !SerializedProperty.EqualContents(it, end))
            {
                // Only the first step descends into the envelope. After that the walk
                // stays at field level, or it would expand every Vector2 into two
                // floats and lose the paired control.
                enterChildren = false;

                if (AlreadyDrawn(it.name)) continue;

                // DEF-4: a deposit draws only what a deposit has.
                if (!CategoryDrawsField(kind, it.name)) continue; // UC-T06-16: category dispatch is shared with the registered serialized-form checks.

                EditorGUILayout.PropertyField(it, true);
            }
        }

        /// <summary>
        /// Fields the header row above already shows, plus the checksum bookkeeping
        /// SpeciesPresets owns - a hand-edited checksum would make a modified
        /// envelope claim to be an untouched preset.
        /// </summary>
        private static bool AlreadyDrawn(string field)
        {
            return field == "displayName"
                || field == "weight"
                || field == "enabled"
                || field == "presetName"
                || field == "presetChecksum";
        }

        private static void DrawIfPresent(SerializedProperty parent, string field)
        {
            SerializedProperty p = parent.FindPropertyRelative(field);
            if (p != null) EditorGUILayout.PropertyField(p);
        }
    }
}
