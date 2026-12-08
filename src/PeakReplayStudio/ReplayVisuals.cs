using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Zorro.Core;
using Object = UnityEngine.Object;

namespace PeakReplayStudio
{
    internal sealed class Recorder
    {
        readonly Dictionary<Transform, int> nodes = new Dictionary<Transform, int>();
        readonly Dictionary<Renderer, int> rendererIds = new Dictionary<Renderer, int>();
        readonly Dictionary<string, int> materialIds = new Dictionary<string, int>();
        readonly List<(Renderer Source, int Id)> sources = new List<(Renderer, int)>();
        readonly List<Transform> transforms = new List<Transform>();
        readonly HashSet<Renderer> seen = new HashSet<Renderer>();
        readonly List<Vector3> players = new List<Vector3>();
        readonly Frame frame = new Frame();
        readonly float started = Time.realtimeSinceStartup;
        float nextFrame, nextScan;
        public readonly ReplayManifest Manifest;
        public readonly ReplayFile.Writer File;

        public Recorder(string path, string build)
        {
            var scene = SceneManager.GetActiveScene();
            Manifest = new ReplayManifest { ScenePath = string.IsNullOrEmpty(scene.path) ? scene.name : scene.path, Build = build };
            File = new ReplayFile.Writer(path);
        }

        public void Tick(float interval)
        {
            float elapsed = Time.realtimeSinceStartup - started;
            if (elapsed < nextFrame) return;
            var camera = Camera.main;
            if (!camera) return;
            nextFrame = elapsed + interval;
            if (elapsed >= nextScan)
            {
                nextScan = elapsed + 0.45f;
                Scan();
            }
            frame.Clear();
            frame.Camera = PoseSample.Capture(camera.transform);
            frame.Fov = camera.fieldOfView;
            frame.Day = DayNightManager.instance ? Mathf.Clamp(DayNightManager.instance.timeOfDay, 0, 48) : 9;
            frame.SegmentMask = 0;
            frame.CampMask = 0;
            frame.Segment = 0;
            var map = Singleton<MapHandler>.Instance;
            if (map && map.segments != null)
            {
                frame.Segment = (int)map.GetCurrentSegment();
                for (int i = 0; i < map.segments.Length && i < 32; i++)
                {
                    var segment = map.segments[i];
                    if (segment.segmentParent && segment.segmentParent.activeSelf) frame.SegmentMask |= 1 << i;
                    if (segment.segmentCampfire && segment.segmentCampfire.activeSelf) frame.CampMask |= 1 << i;
                }
            }
            foreach (var source in sources)
            {
                if (!Visible(source.Source)) continue;
                frame.Surfaces.Add(source.Id);
                var spec = Manifest.Surfaces[source.Id];
                CaptureNode(spec.Node);
                CaptureNode(spec.RootBone);
                foreach (int index in spec.Bones) CaptureNode(index);
            }
            File.Append(File.Count == 0 ? 0 : elapsed, frame);
        }

        static bool Visible(Renderer r) => r && r.enabled && !r.forceRenderingOff &&
            r.gameObject.activeInHierarchy && r.shadowCastingMode != ShadowCastingMode.ShadowsOnly;

        void CaptureNode(int id)
        {
            if (id >= 0 && !frame.Nodes.ContainsKey(id) && transforms[id])
                frame.Nodes.Add(id, PoseSample.Capture(transforms[id]));
        }

        void Scan()
        {
            sources.Clear();
            seen.Clear();
            players.Clear();
            foreach (var character in Character.AllCharacters)
            {
                if (!character || !character.isActiveAndEnabled) continue;
                players.Add(character.Center);
                foreach (var renderer in character.GetComponentsInChildren<Renderer>(true))
                    Track(renderer);
            }
            foreach (var item in Item.ALL_ACTIVE_ITEMS)
            {
                if (!item || !NearPlayer(item.transform.position)) continue;
                foreach (var renderer in item.GetComponentsInChildren<Renderer>(true))
                    Track(renderer);
            }
        }

        bool NearPlayer(Vector3 position)
        {
            foreach (Vector3 player in players)
                if ((player - position).sqrMagnitude <= 45 * 45) return true;
            return false;
        }

        int Node(Transform transform)
        {
            if (!transform) return -1;
            if (nodes.TryGetValue(transform, out int id)) return id;
            if (nodes.Count >= ReplayFile.MaxTracks) throw new InvalidOperationException("Replay transform limit reached.");
            nodes.Add(transform, id = transforms.Count);
            transforms.Add(transform);
            Manifest.NodeCount = transforms.Count;
            return id;
        }

        void Track(Renderer renderer)
        {
            if (!Visible(renderer) || !seen.Add(renderer)) return;
            var skin = renderer as SkinnedMeshRenderer;
            Mesh mesh = skin ? skin.sharedMesh :
                renderer is MeshRenderer && renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
            if (!mesh) return;
            var shared = renderer.sharedMaterials;
            int[] materials = new int[shared.Length];
            if (materials.Length > 32) return;
            for (int i = 0; i < materials.Length; i++) materials[i] = MaterialId(shared[i]);
            if (rendererIds.TryGetValue(renderer, out int id))
            {
                var old = Manifest.Surfaces[id];
                if (old.Mesh == mesh.name && old.Vertices == mesh.vertexCount && Equal(old.Materials, materials))
                {
                    sources.Add((renderer, id));
                    return;
                }
            }

            var bones = skin ? skin.bones : Array.Empty<Transform>();
            if (bones.Length > 512 || Manifest.Surfaces.Count >= ReplayFile.MaxTracks) return;
            var bounds = renderer.localBounds;
            var spec = new SurfaceSpec
            {
                Mesh = mesh.name, Vertices = mesh.vertexCount, Node = Node(renderer.transform), Materials = materials,
                RootBone = skin ? Node(skin.rootBone) : -1, Bones = Array.ConvertAll(bones, Node),
                Bounds = new[] { bounds.center.x, bounds.center.y, bounds.center.z, bounds.size.x, bounds.size.y, bounds.size.z }
            };
            id = Manifest.Surfaces.Count;
            Manifest.Surfaces.Add(spec);
            rendererIds[renderer] = id;
            sources.Add((renderer, id));
        }

        int MaterialId(Material material)
        {
            if (!material || !material.shader) return -1;
            var shader = material.shader;
            var spec = new MaterialSpec
            {
                Name = material.name.Replace(" (Instance)", ""), Shader = shader.name,
                Queue = material.renderQueue, Keywords = material.shaderKeywords
            };
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                if (!material.HasProperty(name)) continue;
                var p = new MaterialProperty { Name = name, Type = (int)type };
                switch (type)
                {
                    case ShaderPropertyType.Texture:
                        Texture texture = material.GetTexture(name);
                        p.Texture = texture ? texture.name : null;
                        Vector2 scale = material.GetTextureScale(name), offset = material.GetTextureOffset(name);
                        p.Values = new[] { scale.x, scale.y, offset.x, offset.y };
                        break;
                    case ShaderPropertyType.Vector:
                    case ShaderPropertyType.Color:
                        Vector4 vector = type == ShaderPropertyType.Color ? (Vector4)material.GetColor(name) : material.GetVector(name);
                        p.Values = new[] { vector.x, vector.y, vector.z, vector.w };
                        break;
                    case ShaderPropertyType.Int:
                        p.Values = new[] { (float)material.GetInteger(name) };
                        break;
                    default:
                        p.Values = new[] { name == "_VertexGhost" ? 0 : material.GetFloat(name) };
                        break;
                }
                spec.Properties.Add(p);
            }
            string signature = JsonConvert.SerializeObject(spec);
            if (materialIds.TryGetValue(signature, out int id)) return id;
            if (Manifest.Materials.Count >= 4096) return -1;
            id = Manifest.Materials.Count;
            materialIds.Add(signature, id);
            Manifest.Materials.Add(spec);
            return id;
        }

        static bool Equal(int[] a, int[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }

    internal sealed class ReplayVisuals : IDisposable
    {
        readonly ReplayManifest manifest;
        readonly Transform[] nodes;
        readonly Renderer[] surfaces;
        readonly Material[] materials;
        readonly GameObject root;
        readonly Dictionary<(string, int), Mesh> meshes = new Dictionary<(string, int), Mesh>();
        readonly Dictionary<(string, string), Material> materialAssets = new Dictionary<(string, string), Material>();
        readonly Dictionary<string, Texture> textures = new Dictionary<string, Texture>();
        readonly bool[] attempted;
        readonly bool[] firstPersonSurfaces;
        readonly List<int> visible = new List<int>();
        readonly HashSet<int> active = new HashSet<int>();
        public int Missing { get; private set; }

        public ReplayVisuals(ReplayManifest manifest)
        {
            this.manifest = manifest;
            nodes = new Transform[manifest.NodeCount];
            surfaces = new Renderer[manifest.Surfaces.Count];
            materials = new Material[manifest.Materials.Count];
            attempted = new bool[surfaces.Length];
            firstPersonSurfaces = new bool[surfaces.Length];
            for (int i = 0; i < surfaces.Length; i++)
            {
                foreach (int id in manifest.Surfaces[i].Materials)
                {
                    if (id < 0 || manifest.Materials[id]?.Properties == null) continue;
                    if (manifest.Materials[id].Properties.Exists(p => p?.Name == "_VertexGhost" || p?.Name == "_VertexGhost1"))
                        firstPersonSurfaces[i] = true;
                }
            }
            root = new GameObject("Replay Studio Visuals");
            foreach (var asset in Resources.FindObjectsOfTypeAll<Mesh>()) meshes[(asset.name, asset.vertexCount)] = asset;
            foreach (var asset in Resources.FindObjectsOfTypeAll<Material>())
                if (asset.shader) materialAssets[(asset.name.Replace(" (Instance)", ""), asset.shader.name)] = asset;
            foreach (var asset in Resources.FindObjectsOfTypeAll<Texture>()) textures[asset.name] = asset;
        }

        Transform Node(int i)
        {
            if (i < 0) return null;
            if (nodes[i]) return nodes[i];
            var node = new GameObject("Track " + i).transform;
            node.SetParent(root.transform, false);
            return nodes[i] = node;
        }

        Material ResolveMaterial(int i)
        {
            if (i < 0) return null;
            if (materials[i]) return materials[i];
            var d = manifest.Materials[i];
            if (d == null || string.IsNullOrEmpty(d.Shader)) return null;
            materialAssets.TryGetValue((d.Name ?? "", d.Shader), out var basis);
            var shader = basis ? basis.shader : Shader.Find(d.Shader);
            if (!shader) shader = Shader.Find("Universal Render Pipeline/Lit");
            if (!shader) return null;
            var material = materials[i] = basis ? new Material(basis) : new Material(shader);
            material.renderQueue = d.Queue;
            if (d.Keywords != null) material.shaderKeywords = d.Keywords;
            if (d.Properties == null) return material;
            foreach (var p in d.Properties)
            {
                if (p?.Values == null || string.IsNullOrEmpty(p.Name) || !material.HasProperty(p.Name)) continue;
                var v = p.Values;
                switch ((ShaderPropertyType)p.Type)
                {
                    case ShaderPropertyType.Texture:
                        if (!string.IsNullOrEmpty(p.Texture) && textures.TryGetValue(p.Texture, out var tex))
                            material.SetTexture(p.Name, tex);
                        if (v.Length == 4)
                        {
                            material.SetTextureScale(p.Name, new Vector2(v[0], v[1]));
                            material.SetTextureOffset(p.Name, new Vector2(v[2], v[3]));
                        }
                        break;
                    case ShaderPropertyType.Color:
                        if (v.Length == 4) material.SetColor(p.Name, new Color(v[0], v[1], v[2], v[3]));
                        break;
                    case ShaderPropertyType.Vector:
                        if (v.Length == 4) material.SetVector(p.Name, new Vector4(v[0], v[1], v[2], v[3]));
                        break;
                    case ShaderPropertyType.Int:
                        if (v.Length == 1) material.SetInteger(p.Name, (int)v[0]);
                        break;
                    default:
                        if (v.Length == 1) material.SetFloat(p.Name, v[0]);
                        break;
                }
            }
            return material;
        }

        Renderer Surface(int id)
        {
            if (attempted[id]) return surfaces[id];
            attempted[id] = true;
            var d = manifest.Surfaces[id];
            if (!meshes.TryGetValue((d.Mesh, d.Vertices), out Mesh mesh))
            {
                Missing++;
                return null;
            }
            var obj = new GameObject(d.Mesh);
            obj.transform.SetParent(Node(d.Node), false);
            Renderer renderer;
            if (d.Bones.Length > 0)
            {
                var skinned = obj.AddComponent<SkinnedMeshRenderer>();
                skinned.sharedMesh = mesh;
                skinned.bones = Array.ConvertAll(d.Bones, Node);
                skinned.rootBone = Node(d.RootBone);
                skinned.updateWhenOffscreen = true;
                float[] b = d.Bounds;
                skinned.localBounds = new Bounds(new Vector3(b[0], b[1], b[2]), new Vector3(b[3], b[4], b[5]));
                renderer = skinned;
            }
            else
            {
                obj.AddComponent<MeshFilter>().sharedMesh = mesh;
                renderer = obj.AddComponent<MeshRenderer>();
            }
            renderer.sharedMaterials = Array.ConvertAll(d.Materials, ResolveMaterial);
            return surfaces[id] = renderer;
        }

        public void Show(Frame a, Frame b, float fraction, Vector3 viewPosition)
        {
            foreach (var node in a.Nodes)
            {
                var pose = b.Nodes.TryGetValue(node.Key, out var end) && Vector3.Distance(node.Value.Position, end.Position) < 8
                    ? PoseSample.Blend(node.Value, end, fraction) : node.Value;
                pose.Apply(Node(node.Key));
            }
            active.Clear();
            foreach (int id in a.Surfaces) active.Add(id);
            foreach (int id in visible)
                if (!active.Contains(id) && surfaces[id]) surfaces[id].enabled = false;
            visible.Clear();
            foreach (int id in a.Surfaces)
            {
                var surface = Surface(id);
                if (!surface) continue;
                surface.enabled = true;
                // PEAK normally hides these surfaces from the local player's lens.
                surface.forceRenderingOff = firstPersonSurfaces[id] && surface.bounds.SqrDistance(viewPosition) < .0256f;
                visible.Add(id);
            }
        }

        public void Dispose()
        {
            Object.Destroy(root);
            foreach (var material in materials) if (material) Object.Destroy(material);
        }
    }
}
