using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace MuddyScrapPileHighlight
{
    /// <summary>
    /// Draws a wireframe of the hit areas of every tracked fragment: the colliders
    /// MineRock5 tests a pickaxe blow against, each shown as the box its own bounds fill,
    /// a volume no mesh shows. Drawn with GL lines in OnRenderObject, so nothing is
    /// spawned under the fragments - the boxes follow their colliders frame by frame and
    /// a mined piece loses its wireframe the moment the game deactivates it.
    /// </summary>
    internal class ColliderBoxes
    {
        private readonly ModConfig config;
        private readonly ManualLogSource log;

        /// <summary>
        /// Reused by every chunk: one non-allocating query per chunk per frame, so the
        /// per-frame path never allocates.
        /// </summary>
        private readonly List<Collider> colliders = new List<Collider>();

        /// <summary>The eight corners of the box being emitted, in corner-index order.</summary>
        private readonly Vector3[] corners = new Vector3[8];

        private Material material;
        private bool loggedShaderError;

        internal ColliderBoxes(ModConfig config, ManualLogSource log)
        {
            this.config = config;
            this.log = log;
        }

        /// <summary>Draws one wireframe per collider of every tracked fragment.</summary>
        internal void Draw(HashSet<GameObject> tracked)
        {
            if (!config.ColliderBoxes.Value || tracked.Count == 0)
            {
                return;
            }

            if (!EnsureMaterial())
            {
                return;
            }

            GL.PushMatrix();
            material.SetPass(0);
            GL.Begin(GL.LINES);
            GL.Color(config.MarkerColor.Value);

            foreach (GameObject chunk in tracked)
            {
                if (chunk == null)
                {
                    continue;
                }

                colliders.Clear();
                chunk.GetComponentsInChildren(true, colliders);
                foreach (Collider collider in colliders)
                {
                    if (
                        collider != null
                        && collider.enabled
                        && collider.gameObject.activeInHierarchy
                    )
                    {
                        EmitBox(collider);
                    }
                }
            }

            GL.End();
            GL.PopMatrix();
        }

        /// <summary>
        /// Emits the twelve edges of one collider: a box collider's own box, a mesh
        /// collider's mesh bounds turned with the piece, and the world bounds of anything
        /// else. The piece colliders are mesh colliders, and their world AABB grows with
        /// the piece's rotation, so it reads far wider than the piece itself; the mesh
        /// bounds in the collider's own space stay on the lump.
        /// </summary>
        private void EmitBox(Collider collider)
        {
            if (collider is BoxCollider box)
            {
                EmitOrientedBox(box.transform, box.center, box.size);
                return;
            }

            if (collider is MeshCollider meshCollider && meshCollider.sharedMesh != null)
            {
                Bounds local = meshCollider.sharedMesh.bounds;
                EmitOrientedBox(meshCollider.transform, local.center, local.size);
                return;
            }

            Bounds bounds = collider.bounds;
            for (int i = 0; i < 8; i++)
            {
                corners[i] = new Vector3(
                    (i & 1) == 0 ? bounds.min.x : bounds.max.x,
                    (i & 2) == 0 ? bounds.min.y : bounds.max.y,
                    (i & 4) == 0 ? bounds.min.z : bounds.max.z
                );
            }

            EmitEdges();
        }

        /// <summary>Fills the corners from a box in a node's local space and draws them.</summary>
        private void EmitOrientedBox(Transform node, Vector3 center, Vector3 size)
        {
            Vector3 half = size * 0.5f;
            for (int i = 0; i < 8; i++)
            {
                Vector3 local =
                    center
                    + new Vector3(
                        (i & 1) == 0 ? -half.x : half.x,
                        (i & 2) == 0 ? -half.y : half.y,
                        (i & 4) == 0 ? -half.z : half.z
                    );
                corners[i] = node.TransformPoint(local);
            }

            EmitEdges();
        }

        /// <summary>Twelve edges: every corner pair that differs along exactly one axis.</summary>
        private void EmitEdges()
        {
            for (int i = 0; i < 8; i++)
            {
                for (int axis = 1; axis <= 4; axis <<= 1)
                {
                    if ((i & axis) == 0)
                    {
                        GL.Vertex(corners[i]);
                        GL.Vertex(corners[i | axis]);
                    }
                }
            }
        }

        /// <summary>
        /// Builds the shared line material the first time a box is drawn. Shader.Find
        /// only sees shaders already in the build, so a miss is reported once instead
        /// of retried: Hidden/Internal-Colored ships with Unity itself.
        /// </summary>
        private bool EnsureMaterial()
        {
            if (material != null)
            {
                return true;
            }

            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
            {
                if (!loggedShaderError)
                {
                    loggedShaderError = true;
                    log.LogError("Line shader not found, collider boxes disabled.");
                }

                return false;
            }

            material = new Material(shader);
            material.hideFlags = HideFlags.HideAndDontSave;
            // Depth-tested like the shell: crypt stone and walls occlude the wireframe,
            // while the lines themselves never write depth.
            if (material.HasProperty("_ZTest"))
            {
                material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            }

            if (material.HasProperty("_ZWrite"))
            {
                material.SetInt("_ZWrite", 0);
            }

            return true;
        }
    }
}
