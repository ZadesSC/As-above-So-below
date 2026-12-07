using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace AsAboveSoBelow
{
    /// <summary>Draw terrain geometry in its destination section while keeping the mesh
    /// coordinates that the terrain shader samples in the source band.</summary>
    public abstract class ABProjectedSectionLayer : SectionLayer
    {
        private readonly Dictionary<(Material material, int drop, int renderLayer), LayerSubMesh> projected = new();
        private readonly List<(LayerSubMesh mesh, int drop)> projectedInOrder = new();

        protected ABProjectedSectionLayer(Section section) : base(section)
        {
        }

        internal LayerSubMesh ProjectedSubMesh(Material material, int drop, int renderLayer = 0)
        {
            if (material == null)
            {
                return null;
            }
            if (drop == 0)
            {
                return GetSubMesh(material);
            }

            var key = (material, drop, renderLayer);
            if (!projected.TryGetValue(key, out LayerSubMesh sub))
            {
                sub = CreateFreeSubMesh(material, Map);
                sub.renderLayer = renderLayer;
                projected.Add(key, sub);
                projectedInOrder.Add((sub, drop));
            }
            return sub;
        }

        internal static LayerSubMesh TerrainSubMesh(MapDrawLayer layer, Material material, int drop)
        {
            if (layer is ABProjectedSectionLayer projectedLayer)
            {
                return projectedLayer.ProjectedSubMesh(projectedLayer.LevelMaterial(material), drop);
            }
            return layer.GetSubMesh(material);
        }

        /// <summary>The submesh for a cap tile or sprite emitted in view coordinates, in the queue of
        /// the level being printed.</summary>
        internal static LayerSubMesh TileSubMesh(MapDrawLayer layer, Material material)
        {
            if (material == null)
            {
                return null;
            }
            if (layer is ABProjectedSectionLayer projectedLayer)
            {
                return projectedLayer.GetSubMesh(projectedLayer.LevelMaterial(material));
            }
            return layer.GetSubMesh(material);
        }

        /// <summary>The material a cap piece draws with on the level this layer is printing: itself,
        /// unless the layer orders levels by render queue.</summary>
        protected virtual Material LevelMaterial(Material capMaterial)
        {
            return capMaterial;
        }

        public override void Regenerate()
        {
            // While building, keep the projected meshes out of vanilla GetSubMesh and
            // the thing printers. Reattach them for vanilla section bounds and disposal.
            int previousCount = projectedInOrder.Count;
            if (previousCount > 0)
            {
                subMeshes.RemoveRange(subMeshes.Count - previousCount, previousCount);
                ClearProjectedMeshes();
            }

            try
            {
                RegenerateGeometry();
                foreach (var (sub, drop) in projectedInOrder)
                {
                    if (sub.verts.Count > 0)
                    {
                        sub.FinalizeMesh(MeshParts.All);
                    }
                }
            }
            finally
            {
                foreach (var (sub, drop) in projectedInOrder)
                {
                    subMeshes.Add(sub);
                }
            }
        }

        protected abstract void RegenerateGeometry();

        protected void ClearProjectedMeshes()
        {
            foreach (var (sub, drop) in projectedInOrder)
            {
                sub.Clear(MeshParts.All);
            }
        }

        public override void RefreshSubMeshBounds()
        {
            base.RefreshSubMeshBounds();
            foreach (var (sub, drop) in projectedInOrder)
            {
                Bounds sourceBounds = sub.mesh.bounds;
                sourceBounds.center -= new Vector3(0f, 0f, drop);
                sub.mesh.bounds = sourceBounds;
            }
        }

        public override void DrawLayer()
        {
            if (!Visible)
            {
                return;
            }

            int regularCount = subMeshes.Count - projectedInOrder.Count;
            for (int i = 0; i < regularCount; i++)
            {
                DrawSubMesh(subMeshes[i], Matrix4x4.identity);
            }
            foreach (var (sub, drop) in projectedInOrder)
            {
                DrawSubMesh(sub, Matrix4x4.Translate(new Vector3(0f, 0f, drop)));
            }
        }

        private static void DrawSubMesh(LayerSubMesh sub, Matrix4x4 transform)
        {
            if (sub.finalized && !sub.disabled)
            {
                Graphics.DrawMesh(sub.mesh, transform, sub.material, sub.renderLayer);
            }
        }
    }
}
