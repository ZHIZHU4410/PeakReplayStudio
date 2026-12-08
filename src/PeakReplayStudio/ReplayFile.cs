using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace PeakReplayStudio
{
    internal struct PoseSample
    {
        public Vector3 Position, Scale;
        public Quaternion Rotation;

        public static PoseSample Capture(Transform t) => new PoseSample
        { Position = t.position, Rotation = t.rotation, Scale = t.lossyScale };

        public static PoseSample Blend(PoseSample a, PoseSample b, float t) => new PoseSample
        {
            Position = Vector3.LerpUnclamped(a.Position, b.Position, t),
            Rotation = Quaternion.SlerpUnclamped(a.Rotation, b.Rotation, t),
            Scale = Vector3.LerpUnclamped(a.Scale, b.Scale, t)
        };

        public void Apply(Transform t)
        {
            t.SetPositionAndRotation(Position, Rotation);
            t.localScale = Scale;
        }

        public void Write(BinaryWriter w)
        {
            w.Write(Position.x); w.Write(Position.y); w.Write(Position.z);
            w.Write(Rotation.x); w.Write(Rotation.y); w.Write(Rotation.z); w.Write(Rotation.w);
            w.Write(Scale.x); w.Write(Scale.y); w.Write(Scale.z);
        }

        public static PoseSample Read(BinaryReader r)
        {
            var p = new PoseSample
            {
                Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Rotation = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Scale = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle())
            };
            Validate(p.Position.x, p.Position.y, p.Position.z, 1000000);
            Validate(p.Scale.x, p.Scale.y, p.Scale.z, 10000);
            Validate(p.Rotation.x, p.Rotation.y, p.Rotation.z, 1.01f);
            if (!(Mathf.Abs(p.Rotation.w) <= 1.01f)) throw new InvalidDataException("Invalid rotation.");
            return p;
        }

        static void Validate(float x, float y, float z, float max)
        {
            if (!(Mathf.Abs(x) <= max && Mathf.Abs(y) <= max && Mathf.Abs(z) <= max))
                throw new InvalidDataException("Invalid transform.");
        }
    }

    [Serializable]
    internal sealed class SurfaceSpec
    {
        public string Mesh;
        public int Vertices, Node, RootBone;
        public int[] Bones, Materials;
        public float[] Bounds;
    }

    [Serializable]
    internal sealed class MaterialSpec
    {
        public string Name, Shader;
        public int Queue;
        public string[] Keywords;
        public List<MaterialProperty> Properties = new List<MaterialProperty>();
    }

    [Serializable]
    internal sealed class MaterialProperty
    {
        public string Name, Texture;
        public float[] Values;
        public int Type;
    }

    [Serializable]
    internal sealed class ReplayManifest
    {
        public string ScenePath, Build;
        public int NodeCount;
        public List<SurfaceSpec> Surfaces = new List<SurfaceSpec>();
        public List<MaterialSpec> Materials = new List<MaterialSpec>();
    }

    internal sealed class Frame
    {
        public PoseSample Camera;
        public float Fov, Day;
        public int SegmentMask, CampMask, Segment;
        public readonly Dictionary<int, PoseSample> Nodes = new Dictionary<int, PoseSample>();
        public readonly List<int> Surfaces = new List<int>();

        public void Clear()
        {
            Nodes.Clear();
            Surfaces.Clear();
        }

        public void Write(BinaryWriter w)
        {
            Camera.Write(w);
            w.Write(Fov); w.Write(Day);
            w.Write(SegmentMask); w.Write(CampMask); w.Write(Segment);
            w.Write(Nodes.Count);
            foreach (var item in Nodes) { w.Write(item.Key); item.Value.Write(w); }
            w.Write(Surfaces.Count);
            foreach (int id in Surfaces) w.Write(id);
        }

        public void Read(BinaryReader r, ReplayManifest m)
        {
            Clear();
            Camera = PoseSample.Read(r);
            Fov = r.ReadSingle(); Day = r.ReadSingle();
            if (!(Fov >= 1 && Fov <= 179 && Day >= 0 && Day <= 48))
                throw new InvalidDataException("Invalid camera or daylight data.");
            SegmentMask = r.ReadInt32(); CampMask = r.ReadInt32(); Segment = r.ReadInt32();
            int count = ReplayFile.Count(r, m.NodeCount);
            for (int i = 0; i < count; i++) Nodes.Add(ReplayFile.Index(r, m.NodeCount), PoseSample.Read(r));
            count = ReplayFile.Count(r, m.Surfaces.Count);
            for (int i = 0; i < count; i++) Surfaces.Add(ReplayFile.Index(r, m.Surfaces.Count));
        }
    }

    internal sealed class ReplayFile : IDisposable
    {
        const uint Magic = 0x32535250; // PRS2
        public const int MaxFrames = 540000;
        public const long MaxBytes = 4L * 1024 * 1024 * 1024;
        public const int MaxTracks = 32768;
        const int MaxManifest = 32 * 1024 * 1024;
        readonly BinaryReader reader;
        readonly (float Time, long Offset)[] index;
        readonly Frame first = new Frame(), second = new Frame();
        int firstIndex = -1;
        public ReplayManifest Manifest { get; }
        public float Duration => index[index.Length - 1].Time;

        public ReplayFile(string path)
        {
            reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            try
            {
                var stream = reader.BaseStream;
                if (reader.ReadUInt32() != Magic || stream.Length > MaxBytes + MaxManifest + 8_000_000)
                    throw new InvalidDataException("Unrecognized replay.");
                long footer = reader.ReadInt64();
                if (footer < 12 || footer > stream.Length - 8)
                    throw new InvalidDataException("Missing replay index.");
                stream.Position = footer;
                int payloadLength = Count(reader, MaxManifest);
                byte[] bytes = reader.ReadBytes(payloadLength);
                if (bytes.Length != payloadLength) throw new EndOfStreamException();
                Manifest = JsonConvert.DeserializeObject<ReplayManifest>(Encoding.UTF8.GetString(bytes), new JsonSerializerSettings { MaxDepth = 16 });
                ValidateManifest(Manifest);
                int count = Count(reader, MaxFrames);
                if (count == 0 || stream.Length - stream.Position != count * 12L)
                    throw new InvalidDataException("Invalid replay index.");
                index = new (float, long)[count];
                float previous = -1;
                long previousOffset = 11;
                for (int i = 0; i < count; i++)
                {
                    float time = reader.ReadSingle();
                    long offset = reader.ReadInt64();
                    if (!(time >= 0 && time > previous && time <= 86400) || offset <= previousOffset || offset >= footer)
                        throw new InvalidDataException("Invalid frame location.");
                    index[i] = (time, offset);
                    previous = time;
                    previousOffset = offset;
                }
            }
            catch { reader.Dispose(); throw; }
        }

        static void ValidateManifest(ReplayManifest manifest)
        {
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.ScenePath) || manifest.NodeCount < 0 ||
                manifest.NodeCount > MaxTracks || manifest.Materials == null || manifest.Surfaces == null ||
                manifest.Materials.Count > MaxTracks || manifest.Surfaces.Count > MaxTracks)
                throw new InvalidDataException("Invalid replay manifest.");
            foreach (var s in manifest.Surfaces)
            {
                if (s == null || s.Bones == null || s.Materials == null || s.Bones.Length > 512 ||
                    s.Materials.Length > 32 || s.Bounds?.Length != 6 || s.Node < 0 || s.Node >= manifest.NodeCount ||
                    s.RootBone < -1 || s.RootBone >= manifest.NodeCount)
                    throw new InvalidDataException("Invalid surface.");
                foreach (int id in s.Bones)
                    if (id < -1 || id >= manifest.NodeCount) throw new InvalidDataException("Invalid bone.");
                foreach (int id in s.Materials)
                    if (id < -1 || id >= manifest.Materials.Count) throw new InvalidDataException("Invalid material.");
            }
        }

        public (Frame A, Frame B, float Fraction) At(float time)
        {
            int low = 0, high = index.Length - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (index[mid].Time <= time) low = mid;
                else high = mid - 1;
            }
            int next = Math.Min(low + 1, index.Length - 1);
            if (firstIndex != low)
            {
                reader.BaseStream.Position = index[low].Offset;
                first.Read(reader, Manifest);
                reader.BaseStream.Position = index[next].Offset;
                second.Read(reader, Manifest);
                firstIndex = low;
            }
            float t = next == low ? 0 : Mathf.InverseLerp(index[low].Time, index[next].Time, time);
            return (first, second, t);
        }

        public static int Count(BinaryReader r, int max)
        {
            int value = r.ReadInt32();
            if (value < 0 || value > max) throw new InvalidDataException("Invalid replay count.");
            return value;
        }

        public static int Index(BinaryReader r, int count) => Count(r, count - 1);
        public void Dispose() => reader.Dispose();

        internal sealed class Writer : IDisposable
        {
            readonly BinaryWriter writer;
            readonly List<(float Time, long Offset)> index = new List<(float, long)>();
            public readonly string Path;
            string Temporary => Path + ".partial";
            public bool AtLimit => index.Count >= MaxFrames || writer.BaseStream.Position >= MaxBytes;
            public int Count => index.Count;

            public Writer(string path)
            {
                Path = path;
                writer = new BinaryWriter(File.Open(Temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                writer.Write(Magic);
                writer.Write(0L);
            }

            public void Append(float time, Frame f)
            {
                if (index.Count > 0 && time <= index[index.Count - 1].Time) return;
                index.Add((time, writer.BaseStream.Position));
                f.Write(writer);
                if (index.Count % 75 == 0) writer.Flush();
            }

            public void Finish(ReplayManifest m)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(m));
                if (bytes.Length > MaxManifest) throw new InvalidDataException("Replay manifest is too large.");
                long footer = writer.BaseStream.Position;
                writer.Write(bytes.Length);
                writer.Write(bytes);
                writer.Write(index.Count);
                foreach (var entry in index) { writer.Write(entry.Time); writer.Write(entry.Offset); }
                writer.BaseStream.Position = 4;
                writer.Write(footer);
                writer.Flush();
                Dispose();
                File.Move(Temporary, Path);
            }

            public void Dispose() => writer.Dispose();
        }
    }
}
