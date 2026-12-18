using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace MuddyScrapPileHighlight
{
    /// <summary>
    /// Draws a translucent unlit copy of every pile mesh, pushed out along its normals
    /// by a few centimetres. The shell is unlit so it stays readable in the pitch-dark
    /// sunken crypts where a plain colour tint of the pile itself would be invisible,
    /// and it keeps the depth test, so terrain and walls still hide what they should.
    ///
    /// Shells are parented under the pile's own renderers: mining a piece, an LOD switch
    /// or a zone unload destroys them with their owner, so only distance changes, the
    /// hotkey and a disabled source renderer need explicit bookkeeping here.
    /// </summary>
    internal class ShellHighlighter
    {
        /// <summary>
        /// Tried in order until one exists in the running game: all are unlit and
        /// alpha-blended except the last, which is the opaque safety net.
        /// </summary>
        private static readonly string[] ShaderCandidates =
        {
            "Sprites/Default",
            "UI/Unlit/Transparent",
            "Custom/Particle (Unlit)",
            "Legacy Shaders/Particles/Alpha Blended",
            "Unlit/Color",
        };

        /// <summary>
        /// The shell's render queue. It stays on Transparent so the depth written by opaque
        /// geometry - crypt stone, walls, terrain - goes on occluding it. A later (Overlay)
        /// queue was tried to draw over water and cost the shell that occlusion, so water is
        /// handled by hiding it (HideCryptWater) instead.
        /// </summary>
        private const int TransparentQueue = 3000;

        /// <summary>
        /// How often the source renderers are re-read to follow mining. The shell only has
        /// to catch a piece being mined away, which the game does over whole seconds, so a
        /// few reads per second is plenty - doing it every frame cost several native calls
        /// per shell for nothing.
        /// </summary>
        private const float RefreshInterval = 0.2f;

        /// <summary>One pile mesh and the shell drawn over it.</summary>
        private sealed class ShellBinding
        {
            internal Renderer Source;
            internal MeshFilter SourceFilter;
            internal MeshFilter ShellFilter;
            internal MeshRenderer Shell;

            /// <summary>The mesh the shell was grown from, to notice the game rewriting it.</summary>
            internal Mesh Mesh;

            /// <summary>Its vertex count, to notice a rewrite that kept the same instance.</summary>
            internal int VertexCount;

            internal bool Visible = true;

            /// <summary>
            /// True for a piece of a fracturable chunk. The game draws those from the
            /// root's combined mesh and keeps their own renderers off, so their shell
            /// follows the piece GameObject instead of its renderer.
            /// </summary>
            internal bool Piece;
        }

        private readonly ModConfig config;
        private readonly ManualLogSource log;

        /// <summary>Tracked pile -> the shells created under it.</summary>
        private readonly Dictionary<GameObject, List<ShellBinding>> shells =
            new Dictionary<GameObject, List<ShellBinding>>();

        /// <summary>Expanded mesh per source mesh: all piles share the prefab meshes.</summary>
        private readonly Dictionary<Mesh, Mesh> expandedMeshes = new Dictionary<Mesh, Mesh>();

        private readonly List<GameObject> removeScratch = new List<GameObject>();

        private Material shellMaterial;
        private string shellTintProperty;
        private float appliedWidth = -1f;
        private Color appliedColor = new Color(0f, 0f, 0f, 0f);

        /// <summary>The second colour: the pieces the next pickaxe blow would hit.</summary>
        private Material targetMaterial;
        private Color appliedTargetColor = new Color(0f, 0f, 0f, 0f);

        /// <summary>Shells currently drawn in the target colour, to put the plain one back.</summary>
        private readonly HashSet<ShellBinding> tinted = new HashSet<ShellBinding>();

        /// <summary>Shells currently hidden by RemoveShell, to put the plain glow back.</summary>
        private readonly HashSet<ShellBinding> suppressed = new HashSet<ShellBinding>();

        /// <summary>The mode the shells were last drawn for, so editing it applies at once.</summary>
        private TargetMode appliedTargetMode;

        /// <summary>The target set the tinted shells reflect, so an unchanged frame is free.</summary>
        private readonly HashSet<MineRock5.HitArea> requestedTargets =
            new HashSet<MineRock5.HitArea>();

        private bool targetDirty;

        /// <summary>Source renderer -> its shell: how a hit area finds the piece it draws.</summary>
        private readonly Dictionary<Renderer, ShellBinding> bindingsBySource =
            new Dictionary<Renderer, ShellBinding>();

        private float nextShaderRetry;
        private float nextStateLog;
        private bool loggedShaderError;
        private bool occluderProbed;
        private float nextWaterNet;
        private bool appliedHideCrypt;
        private float nextRefresh;

        /// <summary>Crypt water surfaces this mod hid, to show them again on restore.</summary>
        private readonly HashSet<Renderer> hiddenWater = new HashSet<Renderer>();

        internal ShellHighlighter(ModConfig config, ManualLogSource log)
        {
            this.config = config;
            this.log = log;
        }

        /// <summary>
        /// Brings the drawn shells in line with the tracked piles and the config.
        /// The per-frame path is a couple of config compares and one timer: pruning and
        /// shell creation only run when a scan actually changed the tracked set, and the
        /// source renderers are re-read a few times a second instead of every frame.
        /// </summary>
        /// <param name="changed">
        /// True when the scan tick just changed the tracked set, so shells have to be
        /// created for new piles and pruned from the ones that left.
        /// </param>
        internal void Sync(HashSet<GameObject> tracked, bool changed)
        {
            // The target colour is drawn on the same shells, so the shells are built
            // whenever either colour is wanted: turning the plain glow off must not take
            // the pickaxe target with it.
            if (!config.Enabled.Value || (!config.Shell.Value && !config.PickaxeTarget.Value))
            {
                Clear();
                return;
            }

            if (!EnsureMaterial())
            {
                return;
            }

            SyncWater();

            float width = config.ShellWidth.Value;
            if (!Mathf.Approximately(width, appliedWidth))
            {
                // The width feeds the expanded meshes, so every shell is rebuilt.
                DestroyShells();
                ClearMeshCache();
                appliedWidth = width;
                changed = true;
            }

            Color color = config.ShellColor.Value;
            if (color != appliedColor)
            {
                shellMaterial.SetColor(shellTintProperty, color);
                appliedColor = color;
            }

            Color targetColor = config.PickaxeTargetColor.Value;
            if (targetMaterial != null && targetColor != appliedTargetColor)
            {
                targetMaterial.SetColor(shellTintProperty, targetColor);
                appliedTargetColor = targetColor;
            }

            if (config.DebugLog.Value)
            {
                ProbeOccluder();
            }

            if (changed)
            {
                Prune(tracked);

                foreach (GameObject pile in tracked)
                {
                    if (pile == null || shells.ContainsKey(pile))
                    {
                        continue;
                    }

                    // A tracked parent already owns everything below it: dressing the child
                    // as well would draw the very same surface twice and flicker.
                    if (HasTrackedAncestor(pile, tracked))
                    {
                        continue;
                    }

                    CreateShells(pile);
                }
            }

            // Mining a piece only has to be picked up within a fraction of a second, so the
            // (several native calls per shell) re-read runs on a timer, not every frame.
            if (Time.time >= nextRefresh)
            {
                nextRefresh = Time.time + RefreshInterval;
                RefreshSources();
            }

            if (targetDirty)
            {
                // The tinted shells were destroyed or rebuilt with the rest: put the target
                // colour back on the pieces the blow would still hit.
                targetDirty = false;
                ApplyTargets();
            }

            if (config.DebugLog.Value && Time.time >= nextStateLog)
            {
                // A compact state line per pile: if no transition ever fires while pieces
                // vanish, this still shows what the game does to them.
                nextStateLog = Time.time + 5f;
                LogBindingStates();
            }
        }

        /// <summary>
        /// Tints the shells of the pieces a pickaxe blow would hit with the target colour,
        /// and puts the shell colour back on the ones it just left. Called every frame, so
        /// an unchanged set costs one compare and touches no renderer.
        /// </summary>
        internal void SyncTargets(HashSet<MineRock5.HitArea> wanted)
        {
            if (!requestedTargets.SetEquals(wanted))
            {
                requestedTargets.Clear();
                requestedTargets.UnionWith(wanted);
                targetDirty = true;
            }

            // Changing the mode changes how the pieces look without changing the set, so
            // it has to mark the shells dirty on its own.
            TargetMode mode = config.PickaxeTargetMode.Value;
            if (mode != appliedTargetMode)
            {
                appliedTargetMode = mode;
                targetDirty = true;
            }

            if (!targetDirty || !EnsureMaterial())
            {
                return;
            }

            targetDirty = false;
            ApplyTargets();
        }

        /// <summary>
        /// Marks the shells of the wanted pieces the way the mode asks - the target colour
        /// or no glow at all - and puts the plain one back on the pieces that just left.
        /// A marked shell is enabled (or hidden) whatever its source renderer says: the
        /// game draws a chunk from its combined mesh and keeps the per-area renderers
        /// switched off, so the piece only ever shows through its own shell.
        /// </summary>
        private void ApplyTargets()
        {
            foreach (ShellBinding binding in tinted)
            {
                RestoreShell(binding);
            }

            foreach (ShellBinding binding in suppressed)
            {
                RestoreShell(binding);
            }

            tinted.Clear();
            suppressed.Clear();

            bool recolour = config.PickaxeTargetMode.Value == TargetMode.Recolour;

            foreach (MineRock5.HitArea area in requestedTargets)
            {
                if (area == null || area.m_meshRenderer == null)
                {
                    continue;
                }

                if (!bindingsBySource.TryGetValue(area.m_meshRenderer, out ShellBinding binding))
                {
                    continue;
                }

                if (binding.Shell == null)
                {
                    continue;
                }

                if (recolour)
                {
                    binding.Shell.sharedMaterial = targetMaterial;
                    binding.Shell.enabled = true;
                    tinted.Add(binding);
                    continue;
                }

                // RemoveShell: no colour of its own, the glow simply goes away and the
                // rock underneath shows as the game draws it.
                binding.Shell.enabled = false;
                suppressed.Add(binding);
            }

            if (config.DebugLog.Value)
            {
                log.LogInfo(
                    $"Pickaxe target shells: {requestedTargets.Count} piece(s) wanted, "
                        + $"{tinted.Count} tinted, {suppressed.Count} hidden, "
                        + $"{bindingsBySource.Count} shell(s) known"
                );
            }
        }

        /// <summary>Puts a shell back to the plain glow, or off when that is not drawn.</summary>
        private void RestoreShell(ShellBinding binding)
        {
            if (binding.Shell == null)
            {
                return;
            }

            binding.Shell.sharedMaterial = shellMaterial;
            binding.Shell.enabled = config.Shell.Value && binding.Visible;
        }

        private void LogBindingStates()
        {
            foreach (KeyValuePair<GameObject, List<ShellBinding>> pair in shells)
            {
                if (pair.Key == null)
                {
                    continue;
                }

                int visibleCount = 0;
                ShellBinding sample = null;
                foreach (ShellBinding binding in pair.Value)
                {
                    if (binding.Shell != null && binding.Shell.enabled)
                    {
                        visibleCount++;
                    }

                    sample = sample ?? binding;
                }

                string state = "<no binding>";
                if (sample != null)
                {
                    Mesh mesh = sample.SourceFilter != null ? sample.SourceFilter.sharedMesh : null;
                    state =
                        sample.Source == null
                            ? "source destroyed"
                            : "active="
                                + sample.Source.gameObject.activeInHierarchy
                                + " enabled="
                                + sample.Source.enabled
                                + " forcedOff="
                                + sample.Source.forceRenderingOff
                                + " layer="
                                + sample.Source.gameObject.layer
                                + " shellActive="
                                + (
                                    sample.Shell != null
                                    && sample.Shell.gameObject.activeInHierarchy
                                )
                                + " mesh="
                                + (mesh != null ? $"{mesh.name} ({mesh.vertexCount}v)" : "<empty>");
                }

                log.LogInfo(
                    $"Shell state {pair.Key.name}: {visibleCount}/{pair.Value.Count} shells "
                        + $"visible; sample: {state}"
                );
            }
        }

        /// <summary>Removes every shell. Called on disable, shutdown and script reload.</summary>
        internal void Clear()
        {
            // Hidden crypt water is global game state, so it is put back even when there
            // was no shell left to destroy. Nothing stays hidden afterwards either, so the
            // next activation re-scans promptly instead of waiting out the slow timer.
            RestoreCryptWater();
            appliedHideCrypt = false;

            if (shells.Count == 0 && expandedMeshes.Count == 0 && appliedWidth < 0f)
            {
                return;
            }

            DestroyShells();
            ClearMeshCache();
            appliedWidth = -1f;
        }

        /// <summary>
        /// Drops the entries whose pile was mined or unloaded - the shells themselves are
        /// already gone, they lived under the pile - the entries that left the tracked set
        /// (out of range, filter edited, mod disabled) and the entries a tracked parent has
        /// taken over. A destroyed key compares equal to any other destroyed key in Unity,
        /// so removal runs through the captured keys only.
        /// </summary>
        private void Prune(HashSet<GameObject> tracked)
        {
            if (shells.Count == 0)
            {
                return;
            }

            removeScratch.Clear();
            foreach (GameObject pile in shells.Keys)
            {
                if (pile == null)
                {
                    // The pile is gone and took its shell children with it.
                    removeScratch.Add(pile);
                    continue;
                }

                if (!tracked.Contains(pile) || HasTrackedAncestor(pile, tracked))
                {
                    DestroyShellsOf(pile);
                    removeScratch.Add(pile);
                }
            }

            foreach (GameObject pile in removeScratch)
            {
                shells.Remove(pile);
            }
        }

        private static bool HasTrackedAncestor(GameObject pile, HashSet<GameObject> tracked)
        {
            Transform parent = pile.transform.parent;
            while (parent != null)
            {
                if (tracked.Contains(parent.gameObject))
                {
                    return true;
                }

                parent = parent.parent;
            }

            return false;
        }

        private void DestroyShellsOf(GameObject pile)
        {
            if (!shells.TryGetValue(pile, out List<ShellBinding> bindings))
            {
                return;
            }

            foreach (ShellBinding binding in bindings)
            {
                if (
                    binding.Source != null
                    && bindingsBySource.TryGetValue(binding.Source, out ShellBinding mapped)
                    && mapped == binding
                )
                {
                    bindingsBySource.Remove(binding.Source);
                }

                tinted.Remove(binding);
                suppressed.Remove(binding);

                if (binding.Shell != null)
                {
                    Object.Destroy(binding.Shell.gameObject);
                }
            }
        }

        /// <summary>
        /// MineRock5 hides mined pieces without destroying them, and the way it takes -
        /// disabling the renderer, forcing it off, emptying or rewriting the mesh, even
        /// changing the layer so the piece falls out of a culled layer - differs from piece
        /// to piece. The shell follows every one of them, so the orange shrinks with the
        /// pile instead of outliving it. A deactivated piece hides its shell without any
        /// help: the shell is a child of it.
        /// </summary>
        private void RefreshSources()
        {
            foreach (List<ShellBinding> bindings in shells.Values)
            {
                foreach (ShellBinding binding in bindings)
                {
                    if (binding.Shell == null)
                    {
                        continue;
                    }

                    Mesh current =
                        binding.SourceFilter != null ? binding.SourceFilter.sharedMesh : null;

                    if (current != binding.Mesh)
                    {
                        // The game swapped the mesh as pieces were mined: grow a new shell
                        // from it, or drop to nothing when it emptied it.
                        binding.Mesh = current;
                        binding.VertexCount = current != null ? current.vertexCount : 0;
                        binding.ShellFilter.sharedMesh =
                            current == null ? null : ResolveShellMesh(current);
                    }
                    else if (current != null && current.vertexCount != binding.VertexCount)
                    {
                        // Or rewrote the mesh in place, keeping the very same instance:
                        // the cached expansion is stale and has to be grown again.
                        int previous = binding.VertexCount;
                        binding.VertexCount = current.vertexCount;
                        DropCachedMesh(current);
                        binding.ShellFilter.sharedMesh = ResolveShellMesh(current);

                        if (config.DebugLog.Value)
                        {
                            log.LogInfo(
                                $"Shell source {DescribeSource(binding)}: mesh rewritten in "
                                    + $" place ({previous} -> {binding.VertexCount} vertices)"
                            );
                        }
                    }

                    if (binding.Source != null)
                    {
                        // Whatever layer hides the piece must hide the shell with it.
                        binding.Shell.gameObject.layer = binding.Source.gameObject.layer;
                    }

                    // A chunk piece is drawn from the root's combined mesh, so the game
                    // keeps its own renderer off for as long as it is there: the piece
                    // GameObject going inactive is what says it was mined away.
                    bool visible =
                        binding.Source != null
                        && current != null
                        && (
                            binding.Piece
                                ? binding.Source.gameObject.activeInHierarchy
                                : binding.Source.enabled && !binding.Source.forceRenderingOff
                        );

                    // A target keeps its shell on whatever its source says: the game draws
                    // a chunk from its combined mesh and leaves the per-area renderers
                    // off, so a piece is only ever visible through its own shell.
                    bool shown =
                        tinted.Contains(binding)
                        || (config.Shell.Value && visible && !suppressed.Contains(binding));
                    if (visible == binding.Visible && shown == binding.Shell.enabled)
                    {
                        continue;
                    }

                    bool changedVisibility = visible != binding.Visible;
                    binding.Visible = visible;
                    binding.Shell.enabled = shown;

                    if (changedVisibility && config.DebugLog.Value)
                    {
                        log.LogInfo(
                            $"Shell source {DescribeSource(binding)}: "
                                + (visible ? "shown again" : $"hidden ({HideReason(binding)})")
                        );
                    }
                }
            }
        }

        /// <summary>Forgets the expansion of a mesh the game rewrote in place.</summary>
        private void DropCachedMesh(Mesh source)
        {
            if (
                expandedMeshes.TryGetValue(source, out Mesh expanded)
                && expanded != null
                && expanded != source
            )
            {
                // Never the source itself: an unreadable mesh is cached as itself.
                Object.Destroy(expanded);
            }

            expandedMeshes.Remove(source);
        }

        private static string DescribeSource(ShellBinding binding)
        {
            if (binding.Source != null)
            {
                return binding.Source.name;
            }

            return binding.SourceFilter != null ? binding.SourceFilter.name : "<destroyed>";
        }

        private static string HideReason(ShellBinding binding)
        {
            if (binding.Source == null)
            {
                return "source destroyed";
            }

            if (binding.Piece)
            {
                return "piece mined";
            }

            if (!binding.Source.enabled)
            {
                return "renderer disabled";
            }

            return binding.Source.forceRenderingOff ? "renderer forced off" : "mesh emptied";
        }

        private void DestroyShells()
        {
            foreach (List<ShellBinding> bindings in shells.Values)
            {
                foreach (ShellBinding binding in bindings)
                {
                    if (binding.Shell != null)
                    {
                        Object.Destroy(binding.Shell.gameObject);
                    }
                }
            }

            shells.Clear();
            bindingsBySource.Clear();
            tinted.Clear();
            suppressed.Clear();

            // Nothing is drawn any more: the next frame has to put the target colour back
            // on the shells the next scan creates.
            targetDirty = requestedTargets.Count > 0;
        }

        private void ClearMeshCache()
        {
            foreach (Mesh mesh in expandedMeshes.Values)
            {
                if (mesh != null)
                {
                    Object.Destroy(mesh);
                }
            }

            expandedMeshes.Clear();
        }

        /// <summary>
        /// Creates one shell per rendered mesh below the pile; meshes without a renderer
        /// (colliders, particle systems) are skipped. Inactive children are included on
        /// purpose: a piece the game activates later (MineRock5 chunks) then carries its
        /// shell already, instead of waiting for a resync that never comes.
        /// </summary>
        private void CreateShells(GameObject pile)
        {
            List<ShellBinding> created = new List<ShellBinding>();

            // A fracturable chunk draws its pieces through one combined mesh on the root.
            // A shell grown from that copy covers the pile whole, so it would sit over the
            // piece the target colour tints and read as a second glow laid on top. Each
            // piece carries its own shell instead, and the one a blow would hit simply
            // changes colour.
            MineRock5 chunk = pile.GetComponent<MineRock5>();

            MeshFilter[] filters = pile.GetComponentsInChildren<MeshFilter>(true);
            foreach (MeshFilter filter in filters)
            {
                Mesh source = filter.sharedMesh;
                MeshRenderer sourceRenderer = filter.GetComponent<MeshRenderer>();
                if (source == null || sourceRenderer == null)
                {
                    continue;
                }

                if (chunk != null && filter == chunk.m_meshFilter)
                {
                    // The chunk's own filter: the mesh every piece is combined into.
                    continue;
                }

                bool piece = chunk != null;
                bool visible = piece
                    ? sourceRenderer.gameObject.activeInHierarchy
                    : sourceRenderer.enabled;

                GameObject shell = new GameObject("MuddyScrapPileHighlight_Shell");
                shell.transform.SetParent(filter.transform, false);

                MeshFilter shellFilter = shell.AddComponent<MeshFilter>();
                shellFilter.sharedMesh = ResolveShellMesh(source);

                MeshRenderer shellRenderer = shell.AddComponent<MeshRenderer>();
                shellRenderer.sharedMaterial = shellMaterial;
                shellRenderer.shadowCastingMode = ShadowCastingMode.Off;
                shellRenderer.receiveShadows = false;
                shellRenderer.lightProbeUsage = LightProbeUsage.Off;
                shellRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
                // With the plain glow off, a shell only ever shows while it is a target.
                shellRenderer.enabled = config.Shell.Value && visible;

                if (!source.isReadable)
                {
                    // No vertex access: grow the shell from the mesh pivot instead.
                    float smallest = Mathf.Max(
                        0.05f,
                        Mathf.Min(source.bounds.size.x, source.bounds.size.y, source.bounds.size.z)
                    );
                    shell.transform.localScale =
                        Vector3.one * (1f + ((2f * appliedWidth) / smallest));
                }

                ShellBinding binding = new ShellBinding
                {
                    Source = sourceRenderer,
                    SourceFilter = filter,
                    ShellFilter = shellFilter,
                    Shell = shellRenderer,
                    Mesh = source,
                    VertexCount = source.vertexCount,
                    Visible = visible,
                    Piece = piece,
                };

                created.Add(binding);

                // MineRock5 keeps the per-area renderers switched off but records them in
                // its hit areas, which is how a piece a blow would hit finds its shell.
                bindingsBySource[sourceRenderer] = binding;
            }

            shells[pile] = created;
            log.LogInfo($"Shells: {created.Count} binding(s) for {pile.name}");

            if (created.Count > 0 && requestedTargets.Count > 0)
            {
                // A shell born after the target was chosen still has to take the colour.
                targetDirty = true;
            }
        }

        /// <summary>
        /// Returns a copy of the source mesh pushed out along its normals, cached because
        /// all piles of a world share the few prefab meshes.
        /// </summary>
        private Mesh ResolveShellMesh(Mesh source)
        {
            if (expandedMeshes.TryGetValue(source, out Mesh cached))
            {
                return cached;
            }

            Mesh expanded = source;
            if (source.isReadable)
            {
                expanded = Object.Instantiate(source);
                expanded.name = source.name + "_MuddyScrapPileHighlight";

                Vector3[] vertices = expanded.vertices;
                Vector3[] normals = expanded.normals;
                bool useNormals = normals != null && normals.Length == vertices.Length;
                Vector3 center = expanded.bounds.center;

                for (int i = 0; i < vertices.Length; i++)
                {
                    Vector3 direction = useNormals ? normals[i] : (vertices[i] - center).normalized;
                    vertices[i] += direction * appliedWidth;
                }

                expanded.vertices = vertices;
                expanded.RecalculateBounds();
            }

            expandedMeshes[source] = expanded;
            return expanded;
        }

        /// <summary>
        /// Builds the shared shell material the first time it is needed. Shader.Find only
        /// sees shaders whose assets are already loaded, so a miss is retried instead of
        /// latched: the first probe runs in a loaded world, never in the main menu.
        /// </summary>
        private bool EnsureMaterial()
        {
            if (shellMaterial != null)
            {
                return true;
            }

            if (Time.time < nextShaderRetry)
            {
                return false;
            }

            foreach (string shaderName in ShaderCandidates)
            {
                Shader shader = Shader.Find(shaderName);
                if (shader == null)
                {
                    continue;
                }

                string tint = FindTintProperty(shader);
                if (tint == null)
                {
                    log.LogInfo($"Shader {shaderName} has no colour property, skipping it");
                    continue;
                }

                shellMaterial = new Material(shader);
                shellTintProperty = tint;
                appliedColor = config.ShellColor.Value;
                shellMaterial.SetColor(tint, appliedColor);

                // The same shader for the pieces a pickaxe blow would hit, with its own
                // colour so switching one piece leaves every other shell alone.
                targetMaterial = new Material(shader);
                appliedTargetColor = config.PickaxeTargetColor.Value;
                targetMaterial.SetColor(tint, appliedTargetColor);

                // Transparent queue, so opaque geometry that wrote depth (crypt stone,
                // walls, terrain) still occludes the shell. Water is handled by hiding it,
                // never by a later queue - that cost the shell its occlusion.
                shellMaterial.renderQueue = TransparentQueue;
                targetMaterial.renderQueue = TransparentQueue;
                log.LogInfo(
                    $"Shell shader: {shaderName}, tint property {tint}, "
                        + $"render queue {shellMaterial.renderQueue}"
                );
                return true;
            }

            if (!loggedShaderError)
            {
                loggedShaderError = true;
                log.LogError(
                    "No usable highlight shader found (tried "
                        + $"{string.Join(", ", ShaderCandidates)}); retrying in 30 s."
                );
            }

            nextShaderRetry = Time.time + 30f;
            return false;
        }

        /// <summary>
        /// Hides the crypt's own water (HideCryptWater) because Custom/Water hardcodes its
        /// depth-write and the shell cannot be composited over it, so it would wash the
        /// glow out. Runs on a timer since water loads and unloads with the zones, but a
        /// HideCryptWater toggle is applied right away; every change is put back on
        /// disable, shutdown or edit.
        /// </summary>
        private void SyncWater()
        {
            bool hideCrypt = config.HideCryptWater.Value;

            // HideCryptWater was just toggled: rescan on the next pass instead of waiting
            // out the slow timer, so the water goes away (or comes back) right away. This
            // method only runs while the mod is active - that is, only inside a crypt - so
            // the rescan never happens outside one.
            if (hideCrypt != appliedHideCrypt)
            {
                appliedHideCrypt = hideCrypt;
                nextWaterNet = 0f;
            }

            // Guarded by the count so the default configuration (off) costs a single bool
            // check per frame instead of walking a collection that is always empty.
            if (!hideCrypt && hiddenWater.Count > 0)
            {
                RestoreCryptWater();
            }

            if (!hideCrypt || Time.time < nextWaterNet)
            {
                return;
            }

            nextWaterNet = Time.time + 15f;

            // The crypt water is not a Water component (the game does not register it), so
            // it is found by name. This is a traversal of every renderer in the loaded
            // scenes - by far the most expensive thing in this method - and crypt water
            // only appears and disappears as zones load, so it runs on its own slow timer.
            Renderer[] all = UnityEngine.Object.FindObjectsByType<Renderer>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None
            );
            foreach (Renderer renderer in all)
            {
                if (renderer != null && renderer.name.Contains("WaterSurface"))
                {
                    ApplyWaterOptions(renderer, hideCrypt);
                }
            }
        }

        private void ApplyWaterOptions(Renderer renderer, bool hideCrypt)
        {
            if (hideCrypt && IsCryptWater(renderer))
            {
                HideWater(renderer);
            }
        }

        /// <summary>
        /// True for a water surface that belongs to a Sunken Crypt - the only water the
        /// piles are ever mined under, and the only one the shell cannot be drawn over.
        /// </summary>
        private static bool IsCryptWater(Renderer renderer)
        {
            for (Transform up = renderer.transform; up != null; up = up.parent)
            {
                if (up.name.IndexOf("SunkenCrypt", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private void HideWater(Renderer renderer)
        {
            if (!renderer.enabled)
            {
                // Already hidden - by an earlier pass or by the game - and only what this
                // mod turned off is worth putting back.
                return;
            }

            renderer.enabled = false;
            hiddenWater.Add(renderer);

            if (config.DebugLog.Value)
            {
                log.LogInfo($"Hid crypt water '{renderer.name}' so the shell shows");
            }
        }

        /// <summary>Shows again every crypt water surface this mod hid.</summary>
        private void RestoreCryptWater()
        {
            foreach (Renderer renderer in hiddenWater)
            {
                if (renderer != null)
                {
                    renderer.enabled = true;
                }
            }

            hiddenWater.Clear();
        }

        /// <summary>
        /// One-shot debug probe: logs the shader and depth-write of a nearby "stone" piece,
        /// to tell apart the two ways crypt geometry can fail to hide the shell - a shader
        /// that never writes depth, versus a shell that is no longer depth-tested.
        /// </summary>
        private void ProbeOccluder()
        {
            if (occluderProbed || !config.DebugLog.Value)
            {
                return;
            }

            Renderer[] all = UnityEngine.Object.FindObjectsByType<Renderer>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None
            );
            foreach (Renderer renderer in all)
            {
                if (
                    renderer == null
                    || renderer.name.IndexOf("stone", System.StringComparison.OrdinalIgnoreCase) < 0
                )
                {
                    continue;
                }

                Material material = renderer.sharedMaterial;
                if (material == null)
                {
                    continue;
                }

                occluderProbed = true;
                log.LogInfo(
                    $"Occluder probe: '{renderer.name}' shader={material.shader?.name} "
                        + $"queue={material.renderQueue} "
                        + $"has_ZWrite={material.HasProperty("_ZWrite")} "
                        + $"(shell: queue {TransparentQueue}, ZTest LEqual)"
                );
                return;
            }
        }

        /// <summary>The main tint of a shader: "_Color" when present, any other colour otherwise.</summary>
        private static string FindTintProperty(Shader shader)
        {
            int count = shader.GetPropertyCount();
            string fallback = null;

            for (int i = 0; i < count; i++)
            {
                if (shader.GetPropertyType(i) != ShaderPropertyType.Color)
                {
                    continue;
                }

                string name = shader.GetPropertyName(i);
                if (name == "_Color")
                {
                    return name;
                }

                fallback = fallback ?? name;
            }

            return fallback;
        }
    }
}
