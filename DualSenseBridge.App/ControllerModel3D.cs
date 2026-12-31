using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using SDL3;

using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector = System.Numerics.Vector3;

namespace DualSenseBridge.App;

internal sealed class ControllerModel3D
{
    private const double ModelWidth = 2.8;
    private readonly Dictionary<SDL.GamepadButton, List<MovingPart>> _buttonParts = new();
    private readonly MovingPart _leftTrigger = new(0.045);
    private readonly MovingPart _rightTrigger = new(0.045);
    private readonly MovingPart _leftStick = new(0.035);
    private readonly MovingPart _rightStick = new(0.035);

    public Model3DGroup Model { get; } = new();

    private ControllerModel3D()
    {
    }

    public static ControllerModel3D Create()
    {
        var model = new ControllerModel3D();
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "dualsense.glb");
        new GlbReader(path).Build(model);
        return model;
    }

    public void SetButtonPressed(SDL.GamepadButton button, bool pressed)
    {
        if (!_buttonParts.TryGetValue(button, out var parts))
        {
            return;
        }

        foreach (var part in parts)
        {
            part.SetAmount(pressed ? 1 : 0);
        }
    }

    public void SetTriggerTravel(bool left, double amount) =>
        (left ? _leftTrigger : _rightTrigger).SetAmount(Math.Clamp(amount, 0, 1));

    public void SetStickPosition(bool left, double x, double y) =>
        (left ? _leftStick : _rightStick).SetStickOffset(Math.Clamp(x, -1, 1) * 0.075, -Math.Clamp(y, -1, 1) * 0.075);

    private void AddButton(SDL.GamepadButton button, MovingPart part)
    {
        if (!_buttonParts.TryGetValue(button, out var parts))
        {
            parts = [];
            _buttonParts.Add(button, parts);
        }

        parts.Add(part);
    }

    private Model3DGroup AddInteractiveGroup(IEnumerable<GeometryModel3D> geometries, MovingPart part)
    {
        var group = new Model3DGroup { Transform = part.Transform };
        foreach (var geometry in geometries)
        {
            group.Children.Add(geometry);
        }

        Model.Children.Add(group);
        return group;
    }

    private sealed class GlbReader
    {
        private readonly string _path;
        private readonly byte[] _bytes;
        private readonly JsonDocument _document;
        private readonly JsonElement _root;
        private readonly JsonElement _bufferViews;
        private readonly JsonElement _accessors;
        private readonly JsonElement _meshes;
        private readonly JsonElement _nodes;
        private readonly JsonElement _materials;
        private readonly JsonElement _images;
        private readonly JsonElement _textures;
        private readonly int _binaryOffset;
        private readonly Dictionary<int, Material> _materialCache = new();
        private readonly Dictionary<int, ImageSource> _imageCache = new();
        private readonly List<Fragment> _fragments = [];
        private readonly List<NumericsVector> _allPositions = [];
        private ControllerModel3D _owner = null!;
        private NumericsMatrix? _meshWorld;
        private NumericsVector _sceneCenter;
        private float _fitScale;

        public GlbReader(string path)
        {
            _path = path;
            _bytes = File.ReadAllBytes(path);
            if (_bytes.Length < 20 || BitConverter.ToUInt32(_bytes, 0) != 0x46546C67 || BitConverter.ToUInt32(_bytes, 4) != 2)
            {
                throw new InvalidDataException("The controller model must be a valid glTF 2.0 GLB file.");
            }

            var jsonLength = checked((int)BitConverter.ToUInt32(_bytes, 12));
            if (20 + jsonLength + 8 > _bytes.Length)
            {
                throw new InvalidDataException("The controller GLB has an incomplete JSON chunk.");
            }

            _document = JsonDocument.Parse(_bytes.AsMemory(20, jsonLength));
            _root = _document.RootElement;
            var binaryHeader = 20 + jsonLength;
            var binaryLength = checked((int)BitConverter.ToUInt32(_bytes, binaryHeader));
            var binaryType = BitConverter.ToUInt32(_bytes, binaryHeader + 4);
            if (binaryType != 0x004E4942 || binaryHeader + 8 + binaryLength > _bytes.Length)
            {
                throw new InvalidDataException("The controller GLB has no complete binary geometry chunk.");
            }

            _binaryOffset = binaryHeader + 8;
            _bufferViews = _root.GetProperty("bufferViews");
            _accessors = _root.GetProperty("accessors");
            _meshes = _root.GetProperty("meshes");
            _nodes = _root.GetProperty("nodes");
            _materials = _root.TryGetProperty("materials", out var materials) ? materials : default;
            _images = _root.TryGetProperty("images", out var images) ? images : default;
            _textures = _root.TryGetProperty("textures", out var textures) ? textures : default;
        }

        public void Build(ControllerModel3D owner)
        {
            _owner = owner;
            try
            {
                ReadScene();
                if (_allPositions.Count == 0)
                {
                    throw new InvalidDataException("The controller GLB contains no triangle geometry.");
                }

                var minimum = new NumericsVector(_allPositions.Min(point => point.X), _allPositions.Min(point => point.Y), _allPositions.Min(point => point.Z));
                var maximum = new NumericsVector(_allPositions.Max(point => point.X), _allPositions.Max(point => point.Y), _allPositions.Max(point => point.Z));
                _sceneCenter = (minimum + maximum) / 2;
                _fitScale = (float)(ModelWidth / Math.Max(0.001, maximum.X - minimum.X));

                var geometryByFragment = _fragments.Select(CreateGeometry).ToArray();
                AddMappedParts(geometryByFragment);
                _document.Dispose();
            }
            catch
            {
                _document.Dispose();
                throw;
            }
        }

        private void ReadScene()
        {
            if (!_root.TryGetProperty("scenes", out var scenes) || scenes.GetArrayLength() == 0)
            {
                throw new InvalidDataException("The controller GLB does not declare a scene.");
            }

            var sceneIndex = _root.TryGetProperty("scene", out var selectedScene) ? selectedScene.GetInt32() : 0;
            var scene = scenes[sceneIndex];
            var identity = NumericsMatrix.Identity;
            foreach (var rootNode in scene.GetProperty("nodes").EnumerateArray())
            {
                ReadNode(rootNode.GetInt32(), identity);
            }
        }

        private void ReadNode(int nodeIndex, NumericsMatrix parentWorld)
        {
            var node = _nodes[nodeIndex];
            var local = ReadNodeTransform(node);
            var world = local * parentWorld;
            if (node.TryGetProperty("mesh", out var meshIndex))
            {
                _meshWorld ??= world;
                ReadMesh(node.GetProperty("name").GetString() ?? "Controller part", _meshes[meshIndex.GetInt32()], world);
            }

            if (node.TryGetProperty("children", out var children))
            {
                foreach (var child in children.EnumerateArray())
                {
                    ReadNode(child.GetInt32(), world);
                }
            }
        }

        private static NumericsMatrix ReadNodeTransform(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out var matrix))
            {
                var values = matrix.EnumerateArray().Select(value => value.GetSingle()).ToArray();
                if (values.Length != 16)
                {
                    throw new InvalidDataException("The controller GLB contains a node matrix with an invalid size.");
                }

                return new NumericsMatrix(
                    values[0], values[1], values[2], values[3],
                    values[4], values[5], values[6], values[7],
                    values[8], values[9], values[10], values[11],
                    values[12], values[13], values[14], values[15]);
            }

            var translation = ReadVector(node, "translation", NumericsVector.Zero);
            var scale = ReadVector(node, "scale", NumericsVector.One);
            var rotation = System.Numerics.Quaternion.Identity;
            if (node.TryGetProperty("rotation", out var rotationValues))
            {
                var values = rotationValues.EnumerateArray().Select(value => value.GetSingle()).ToArray();
                rotation = new System.Numerics.Quaternion(values[0], values[1], values[2], values[3]);
            }

            return NumericsMatrix.CreateScale(scale)
                * NumericsMatrix.CreateFromQuaternion(rotation)
                * NumericsMatrix.CreateTranslation(translation);
        }

        private void ReadMesh(string nodeName, JsonElement mesh, NumericsMatrix world)
        {
            foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
            {
                if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4)
                {
                    continue;
                }

                if (!primitive.TryGetProperty("indices", out var indexAccessor)
                    || !primitive.GetProperty("attributes").TryGetProperty("POSITION", out var positionAccessor))
                {
                    continue;
                }

                var localPositions = ReadVector3Accessor(positionAccessor.GetInt32());
                var positions = localPositions.Select(point => Orient(Vector3.Transform(point, world))).ToArray();
                var normals = primitive.GetProperty("attributes").TryGetProperty("NORMAL", out var normalAccessor)
                    ? ReadVector3Accessor(normalAccessor.GetInt32()).Select(normal => Orient(NormalizeNormal(Vector3.TransformNormal(normal, world)))).ToArray()
                    : [];
                var textureCoordinates = primitive.GetProperty("attributes").TryGetProperty("TEXCOORD_0", out var uvAccessor)
                    ? ReadVector2Accessor(uvAccessor.GetInt32())
                    : [];
                var indices = ReadIndexAccessor(indexAccessor.GetInt32());
                var materialIndex = primitive.TryGetProperty("material", out var material) ? material.GetInt32() : -1;
                var sourceName = nodeName;
                var geometryMaterial = GetMaterial(materialIndex);

                foreach (var fragment in SplitConnectedComponents(sourceName, positions, localPositions, normals, textureCoordinates, indices, geometryMaterial, materialIndex))
                {
                    _fragments.Add(fragment);
                }

                _allPositions.AddRange(positions);
            }
        }

        private IEnumerable<Fragment> SplitConnectedComponents(
            string sourceName,
            NumericsVector[] positions,
            NumericsVector[] sourcePositions,
            NumericsVector[] normals,
            System.Windows.Point[] textureCoordinates,
            int[] indices,
            Material material,
            int materialIndex)
        {
            var parents = Enumerable.Range(0, positions.Length).ToArray();
            int Find(int value)
            {
                while (parents[value] != value)
                {
                    parents[value] = parents[parents[value]];
                    value = parents[value];
                }

                return value;
            }

            void Join(int first, int second)
            {
                first = Find(first);
                second = Find(second);
                if (first != second)
                {
                    parents[second] = first;
                }
            }

            for (var index = 0; index + 2 < indices.Length; index += 3)
            {
                Join(indices[index], indices[index + 1]);
                Join(indices[index + 1], indices[index + 2]);
            }

            var triangles = new Dictionary<int, List<int>>();
            for (var index = 0; index + 2 < indices.Length; index += 3)
            {
                var root = Find(indices[index]);
                if (!triangles.TryGetValue(root, out var partIndices))
                {
                    partIndices = [];
                    triangles.Add(root, partIndices);
                }

                partIndices.Add(indices[index]);
                partIndices.Add(indices[index + 1]);
                partIndices.Add(indices[index + 2]);
            }

            foreach (var partIndices in triangles.Values)
            {
                var oldToNew = new Dictionary<int, int>();
                var partPositions = new List<NumericsVector>();
                var partSourcePositions = new List<NumericsVector>();
                var partNormals = new List<NumericsVector>();
                var partUvs = new List<System.Windows.Point>();
                var partTriangles = new List<int>(partIndices.Count);
                foreach (var oldIndex in partIndices)
                {
                    if (!oldToNew.TryGetValue(oldIndex, out var newIndex))
                    {
                        newIndex = oldToNew.Count;
                        oldToNew.Add(oldIndex, newIndex);
                        partPositions.Add(positions[oldIndex]);
                        partSourcePositions.Add(sourcePositions[oldIndex]);
                        if (normals.Length == positions.Length)
                        {
                            partNormals.Add(normals[oldIndex]);
                        }

                        if (textureCoordinates.Length == positions.Length)
                        {
                            partUvs.Add(textureCoordinates[oldIndex]);
                        }
                    }

                    partTriangles.Add(newIndex);
                }

                var center = new NumericsVector(
                    partPositions.Average(point => point.X),
                    partPositions.Average(point => point.Y),
                    partPositions.Average(point => point.Z));
                var rawCenter = new NumericsVector(
                    partSourcePositions.Average(point => point.X),
                    partSourcePositions.Average(point => point.Y),
                    partSourcePositions.Average(point => point.Z));
                var min = new NumericsVector(partPositions.Min(point => point.X), partPositions.Min(point => point.Y), partPositions.Min(point => point.Z));
                var max = new NumericsVector(partPositions.Max(point => point.X), partPositions.Max(point => point.Y), partPositions.Max(point => point.Z));
                yield return new Fragment(
                    sourceName,
                    center,
                    rawCenter,
                    max.X - min.X,
                    max.Y - min.Y,
                    max.Z - min.Z,
                    partPositions.ToArray(),
                    partNormals.ToArray(),
                    partUvs.ToArray(),
                    partTriangles.ToArray(),
                    material,
                    materialIndex);
            }
        }

        private GeometryModel3D CreateGeometry(Fragment fragment)
        {
            var mesh = new MeshGeometry3D();
            foreach (var point in fragment.Positions)
            {
                var fitted = (point - _sceneCenter) * _fitScale;
                mesh.Positions.Add(new Point3D(fitted.X, fitted.Y, fitted.Z));
            }

            foreach (var normal in fragment.Normals)
            {
                mesh.Normals.Add(new Vector3D(normal.X, normal.Y, normal.Z));
            }

            foreach (var uv in fragment.TextureCoordinates)
            {
                mesh.TextureCoordinates.Add(new System.Windows.Point(uv.X, uv.Y));
            }

            foreach (var index in fragment.Indices)
            {
                mesh.TriangleIndices.Add(index);
            }

            mesh.Freeze();
            return new GeometryModel3D(mesh, fragment.Material) { BackMaterial = fragment.Material };
        }

        private void AddMappedParts(IReadOnlyList<GeometryModel3D> geometries)
        {
            var assigned = new HashSet<int>();
            void MapButton(SDL.GamepadButton button, string source, double x, double z, double radius, double maxWidth, double maxHeight, double maxDepth, double pressDepth = 0.065, ButtonSymbol? symbol = null, double symbolCompensation = 0)
            {
                var target = new NumericsVector((float)x, (float)z, 0);
                var matches = FindFragments(source, target, radius, maxWidth, maxHeight, maxDepth, assigned);
                if (matches.Count == 0 && !symbol.HasValue)
                {
                    return;
                }

                var part = new MovingPart(pressDepth);
                _owner.AddButton(button, part);
                var group = _owner.AddInteractiveGroup(matches.Select(index => geometries[index]), part);
                if (symbol.HasValue)
                {
                    var icon = CreateSymbolGeometry(symbol.Value, x, z);
                    // Keep the printed mark attached to its cap so the glyph visibly
                    // depresses with the button instead of appearing stationary.
                    part.AttachSymbol(icon, symbolCompensation);
                    group.Children.Add(icon);
                }

                foreach (var index in matches)
                {
                    assigned.Add(index);
                }
            }

            void MapStick(bool left, double x)
            {
                var target = new NumericsVector((float)x, -0.02f, 0);
                var matches = FindFragments("Thumb_Top", target, 0.18, 0.36, 0.34, 0.14, assigned);
                var part = left ? _owner._leftStick : _owner._rightStick;
                if (matches.Count == 0)
                {
                    matches = FindFragments("Front_Base", target, 0.18, 0.36, 0.34, 0.14, assigned);
                }

                if (matches.Count == 0)
                {
                    return;
                }

                _owner.AddButton(left ? SDL.GamepadButton.LeftStick : SDL.GamepadButton.RightStick, part);
                _owner.AddInteractiveGroup(matches.Select(index => geometries[index]), part);
                foreach (var index in matches)
                {
                    assigned.Add(index);
                }
            }

            void MapDPad()
            {
                var buttons = new[]
                {
                    (Button: SDL.GamepadButton.DPadUp, X: -1.75, Z: 0.41, Symbol: ButtonSymbol.ArrowUp),
                    (Button: SDL.GamepadButton.DPadDown, X: -1.75, Z: 0.19, Symbol: ButtonSymbol.ArrowDown),
                    (Button: SDL.GamepadButton.DPadLeft, X: -1.64, Z: 0.30, Symbol: ButtonSymbol.ArrowLeft),
                    (Button: SDL.GamepadButton.DPadRight, X: -1.85, Z: 0.30, Symbol: ButtonSymbol.ArrowRight)
                };
                var matches = buttons.ToDictionary(button => button.Button, _ => new List<int>());

                // The GLB stores the D-pad as many tiny disconnected triangles. Assign
                // each triangle to its nearest key in one pass so the order of the
                // buttons cannot steal edge pieces and leave another key looking split.
                foreach (var (fragment, index) in _fragments.Select((fragment, index) => (fragment, index)))
                {
                    if (assigned.Contains(index)
                        || !fragment.Name.Contains("Buttons", StringComparison.OrdinalIgnoreCase)
                        || fragment.Width > 0.17
                        || fragment.Height > 0.16
                        || fragment.Depth > 0.15)
                    {
                        continue;
                    }

                    var closest = buttons
                        .Select(button =>
                        {
                            var dx = fragment.SourceCenter.X - button.X;
                            var dz = fragment.SourceCenter.Z - button.Z;
                            return (Button: button, Distance: Math.Sqrt(dx * dx + dz * dz));
                        })
                        .OrderBy(candidate => candidate.Distance)
                        .First();
                    if (closest.Distance <= 0.10)
                    {
                        matches[closest.Button.Button].Add(index);
                    }
                }

                foreach (var button in buttons)
                {
                    var part = new MovingPart(0.035);
                    _owner.AddButton(button.Button, part);
                    var group = _owner.AddInteractiveGroup(matches[button.Button].Select(index => geometries[index]), part);
                    var icon = CreateSymbolGeometry(button.Symbol, button.X, button.Z);
                    part.AttachSymbol(icon, 0);
                    group.Children.Add(icon);
                    foreach (var index in matches[button.Button])
                    {
                        assigned.Add(index);
                    }
                }
            }

            // Source coordinates are centered on the controller at x=-2.34; positive z is the top edge.
            MapDPad();

            MapButton(SDL.GamepadButton.North, "Buttons", -2.95, 0.45, 0.10, 0.17, 0.16, 0.15, 0.035, ButtonSymbol.Triangle);
            MapButton(SDL.GamepadButton.East, "Buttons", -3.06, 0.32, 0.10, 0.17, 0.16, 0.15, 0.035, ButtonSymbol.Circle);
            MapButton(SDL.GamepadButton.South, "Buttons", -2.95, 0.18, 0.10, 0.17, 0.16, 0.15, 0.035, ButtonSymbol.Cross);
            MapButton(SDL.GamepadButton.West, "Buttons", -2.84, 0.32, 0.10, 0.17, 0.16, 0.15, 0.035, ButtonSymbol.Square);

            MapShoulder(true, -1.72, geometries, assigned);
            MapShoulder(false, -2.95, geometries, assigned);
            MapTrigger(true, -1.72, geometries, assigned);
            MapTrigger(false, -2.95, geometries, assigned);

            MapButton(SDL.GamepadButton.Touchpad, "Emmissive", -2.34, 0.42, 0.48, 1.0, 0.40, 0.22, 0.02);
            MapButton(SDL.GamepadButton.Back, "SPCB", -1.89, 0.50, 0.12, 0.18, 0.18, 0.18, 0.08);
            MapButton(SDL.GamepadButton.Start, "SPCB", -2.80, 0.50, 0.12, 0.18, 0.18, 0.18, 0.08);
            MapButton(SDL.GamepadButton.Guide, "Logo", -2.34, 0.08, 0.12, 0.20, 0.15, 0.14);
            MapButton(SDL.GamepadButton.Misc1, "Buttons", -2.34, 0.58, 0.10, 0.20, 0.15, 0.14);

            MapStick(true, -2.02);
            MapStick(false, -2.65);

            for (var index = 0; index < geometries.Count; index++)
            {
                if (!assigned.Contains(index))
                {
                    _owner.Model.Children.Add(geometries[index]);
                }
            }
        }

        private void MapShoulder(bool left, double x, IReadOnlyList<GeometryModel3D> geometries, HashSet<int> assigned)
        {
            var matches = _fragments
                .Select((fragment, index) => (fragment, index))
                .Where(item => !assigned.Contains(item.index)
                    && item.fragment.Name.Contains("Trigger_Buttons", StringComparison.OrdinalIgnoreCase)
                    && item.fragment.SourceCenter.Y >= 0.27f
                    && item.fragment.SourceCenter.Z >= 0.47f
                    && Math.Abs(item.fragment.SourceCenter.X - x) <= 0.22)
                .Select(item => item.index)
                .ToList();
            if (matches.Count == 0)
            {
                return;
            }

            var part = new MovingPart(0.075);
            _owner.AddButton(left ? SDL.GamepadButton.LeftShoulder : SDL.GamepadButton.RightShoulder, part);
            _owner.AddInteractiveGroup(matches.Select(index => geometries[index]), part);
            foreach (var index in matches)
            {
                assigned.Add(index);
            }
        }

        private void MapTrigger(bool left, double x, IReadOnlyList<GeometryModel3D> geometries, HashSet<int> assigned)
        {
            var matches = _fragments
                .Select((fragment, index) => (fragment, index))
                .Where(item => !assigned.Contains(item.index)
                    && item.fragment.Name.Contains("Trigger_Buttons", StringComparison.OrdinalIgnoreCase)
                    && item.fragment.SourceCenter.Y < 0.27f
                    && Math.Abs(item.fragment.SourceCenter.X - x) <= 0.25)
                .Select(item => item.index)
                .ToList();
            if (matches.Count == 0)
            {
                return;
            }

            var part = left ? _owner._leftTrigger : _owner._rightTrigger;
            _owner.AddInteractiveGroup(matches.Select(index => geometries[index]), part);
            foreach (var index in matches)
            {
                assigned.Add(index);
            }
        }

        private GeometryModel3D CreateSymbolGeometry(ButtonSymbol symbol, double rawX, double rawZ)
        {
            var surface = ToFittedPoint(new NumericsVector((float)rawX, 0.575f, (float)rawZ));
            var unitScale = Vector3.TransformNormal(NumericsVector.UnitX, _meshWorld!.Value).Length() * _fitScale;
            var radius = unitScale * 0.035;
            var lineWidth = unitScale * 0.006;
            var mesh = new MeshGeometry3D();

            void AddSegment(double startX, double startY, double endX, double endY, double width)
            {
                var dx = endX - startX;
                var dy = endY - startY;
                var length = Math.Sqrt(dx * dx + dy * dy);
                if (length < 1e-8)
                {
                    return;
                }

                var normalX = -dy / length * width / 2;
                var normalY = dx / length * width / 2;
                var first = mesh.Positions.Count;
                const double surfaceLift = 0.022;
                mesh.Positions.Add(new Point3D(surface.X + startX + normalX, surface.Y + startY + normalY, surface.Z + surfaceLift));
                mesh.Positions.Add(new Point3D(surface.X + startX - normalX, surface.Y + startY - normalY, surface.Z + surfaceLift));
                mesh.Positions.Add(new Point3D(surface.X + endX - normalX, surface.Y + endY - normalY, surface.Z + surfaceLift));
                mesh.Positions.Add(new Point3D(surface.X + endX + normalX, surface.Y + endY + normalY, surface.Z + surfaceLift));
                mesh.TriangleIndices.Add(first);
                mesh.TriangleIndices.Add(first + 1);
                mesh.TriangleIndices.Add(first + 2);
                mesh.TriangleIndices.Add(first);
                mesh.TriangleIndices.Add(first + 2);
                mesh.TriangleIndices.Add(first + 3);
            }

            if (symbol == ButtonSymbol.Circle)
            {
                const int segments = 28;
                for (var index = 0; index < segments; index++)
                {
                    var firstAngle = 2 * Math.PI * index / segments;
                    var secondAngle = 2 * Math.PI * (index + 1) / segments;
                    AddSegment(radius * Math.Cos(firstAngle), radius * Math.Sin(firstAngle), radius * Math.Cos(secondAngle), radius * Math.Sin(secondAngle), lineWidth);
                }
            }
            else if (symbol == ButtonSymbol.Triangle)
            {
                AddSegment(0, radius, -radius * 0.86, -radius * 0.70, lineWidth);
                AddSegment(-radius * 0.86, -radius * 0.70, radius * 0.86, -radius * 0.70, lineWidth);
                AddSegment(radius * 0.86, -radius * 0.70, 0, radius, lineWidth);
            }
            else if (symbol == ButtonSymbol.Square)
            {
                AddSegment(-radius * 0.72, -radius * 0.72, radius * 0.72, -radius * 0.72, lineWidth);
                AddSegment(radius * 0.72, -radius * 0.72, radius * 0.72, radius * 0.72, lineWidth);
                AddSegment(radius * 0.72, radius * 0.72, -radius * 0.72, radius * 0.72, lineWidth);
                AddSegment(-radius * 0.72, radius * 0.72, -radius * 0.72, -radius * 0.72, lineWidth);
            }
            else if (symbol == ButtonSymbol.Cross)
            {
                AddSegment(-radius * 0.72, -radius * 0.72, radius * 0.72, radius * 0.72, lineWidth * 1.25);
                AddSegment(-radius * 0.72, radius * 0.72, radius * 0.72, -radius * 0.72, lineWidth * 1.25);
            }
            else
            {
                var direction = symbol switch
                {
                    ButtonSymbol.ArrowUp => new Point(0, 1),
                    ButtonSymbol.ArrowDown => new Point(0, -1),
                    ButtonSymbol.ArrowLeft => new Point(-1, 0),
                    _ => new Point(1, 0)
                };
                var perpendicular = new Point(-direction.Y, direction.X);
                var tip = new Point(direction.X * radius * 0.85, direction.Y * radius * 0.85);
                var leftWing = new Point(direction.X * radius * 0.05 + perpendicular.X * radius * 0.62, direction.Y * radius * 0.05 + perpendicular.Y * radius * 0.62);
                var rightWing = new Point(direction.X * radius * 0.05 - perpendicular.X * radius * 0.62, direction.Y * radius * 0.05 - perpendicular.Y * radius * 0.62);
                AddSegment(tip.X, tip.Y, leftWing.X, leftWing.Y, lineWidth);
                AddSegment(tip.X, tip.Y, rightWing.X, rightWing.Y, lineWidth);
                AddSegment(leftWing.X, leftWing.Y, rightWing.X, rightWing.Y, lineWidth);
            }

            var darkMark = new SolidColorBrush(Color.FromRgb(30, 37, 51));
            var markMaterial = new MaterialGroup();
            markMaterial.Children.Add(new DiffuseMaterial(darkMark));
            markMaterial.Children.Add(new EmissiveMaterial(darkMark));
            markMaterial.Freeze();
            mesh.Freeze();
            return new GeometryModel3D(mesh, markMaterial) { BackMaterial = markMaterial };
        }

        private Point3D ToFittedPoint(NumericsVector sourcePoint)
        {
            var oriented = Orient(Vector3.Transform(sourcePoint, _meshWorld!.Value));
            var fitted = (oriented - _sceneCenter) * _fitScale;
            return new Point3D(fitted.X, fitted.Y, fitted.Z);
        }

        private List<int> FindFragments(string source, NumericsVector target, double radius, double maxWidth, double maxHeight, double maxDepth, HashSet<int> assigned)
        {
            var candidates = _fragments
                .Select((fragment, index) => (fragment, index))
                .Where(item => !assigned.Contains(item.index)
                    && item.fragment.Name.Contains(source, StringComparison.OrdinalIgnoreCase)
                    && item.fragment.Width <= maxWidth
                    && item.fragment.Height <= maxHeight
                    && item.fragment.Depth <= maxDepth)
                .Select(item => (item.index, Distance: Math.Sqrt(Math.Pow(item.fragment.SourceCenter.X - target.X, 2) + Math.Pow(item.fragment.SourceCenter.Z - target.Y, 2))))
                .Where(item => item.Distance <= radius)
                .OrderBy(item => item.Distance)
                .ToArray();

            return candidates.Select(item => item.index).ToList();
        }

        private Material GetMaterial(int materialIndex)
        {
            if (materialIndex < 0 || _materials.ValueKind != JsonValueKind.Array || materialIndex >= _materials.GetArrayLength())
            {
                return new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(224, 230, 239)));
            }

            if (_materialCache.TryGetValue(materialIndex, out var cached))
            {
                return cached;
            }

            var gltfMaterial = _materials[materialIndex];
            var pbr = gltfMaterial.TryGetProperty("pbrMetallicRoughness", out var pbrMaterial) ? pbrMaterial : default;
            Brush brush = new SolidColorBrush(Color.FromRgb(220, 225, 233));
            if (pbr.ValueKind == JsonValueKind.Object)
            {
                if (pbr.TryGetProperty("baseColorFactor", out var factor))
                {
                    var channels = factor.EnumerateArray().Select(value => (byte)Math.Clamp((int)Math.Round(value.GetSingle() * 255), 0, 255)).ToArray();
                    brush = new SolidColorBrush(Color.FromArgb(channels.Length > 3 ? channels[3] : (byte)255, channels[0], channels[1], channels[2]));
                }

                if (pbr.TryGetProperty("baseColorTexture", out var baseTexture)
                    && _textures.ValueKind == JsonValueKind.Array
                    && _images.ValueKind == JsonValueKind.Array)
                {
                    var textureIndex = baseTexture.GetProperty("index").GetInt32();
                    if (textureIndex >= 0 && textureIndex < _textures.GetArrayLength())
                    {
                        var texture = _textures[textureIndex];
                        if (texture.TryGetProperty("source", out var imageIndex))
                        {
                            var image = ReadImage(imageIndex.GetInt32());
                            if (image is not null)
                            {
                                brush = new ImageBrush(image) { Stretch = Stretch.Fill, TileMode = TileMode.None };
                            }
                        }
                    }
                }
            }

            var group = new MaterialGroup();
            group.Children.Add(new DiffuseMaterial(brush));
            group.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(80, 230, 240, 255)), 18));
            group.Freeze();
            _materialCache.Add(materialIndex, group);
            return group;
        }

        private ImageSource? ReadImage(int imageIndex)
        {
            if (imageIndex < 0 || imageIndex >= _images.GetArrayLength())
            {
                return null;
            }

            if (_imageCache.TryGetValue(imageIndex, out var cached))
            {
                return cached;
            }

            var image = _images[imageIndex];
            if (!image.TryGetProperty("bufferView", out var viewIndex))
            {
                var uri = image.TryGetProperty("uri", out var uriValue) ? uriValue.GetString() : null;
                if (uri is null || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var externalPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_path) ?? string.Empty, uri));
                if (!File.Exists(externalPath))
                {
                    return null;
                }

                using var fileStream = File.OpenRead(externalPath);
                return DecodeImage(fileStream, imageIndex);
            }

            var view = _bufferViews[viewIndex.GetInt32()];
            var offset = _binaryOffset + GetInt(view, "byteOffset");
            var length = GetInt(view, "byteLength");
            using var stream = new MemoryStream(_bytes, offset, length, writable: false, publiclyVisible: false);
            return DecodeImage(stream, imageIndex);
        }

        private ImageSource DecodeImage(Stream stream, int imageIndex)
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            _imageCache[imageIndex] = bitmap;
            return bitmap;
        }

        private NumericsVector[] ReadVector3Accessor(int accessorIndex)
        {
            var accessor = _accessors[accessorIndex];
            var view = _bufferViews[accessor.GetProperty("bufferView").GetInt32()];
            var count = accessor.GetProperty("count").GetInt32();
            var offset = _binaryOffset + GetInt(view, "byteOffset") + GetInt(accessor, "byteOffset");
            var stride = GetInt(view, "byteStride");
            if (stride == 0)
            {
                stride = 12;
            }

            var values = new NumericsVector[count];
            for (var index = 0; index < count; index++)
            {
                var itemOffset = offset + index * stride;
                values[index] = new NumericsVector(
                    ReadFloat(accessor, itemOffset),
                    ReadFloat(accessor, itemOffset + 4),
                    ReadFloat(accessor, itemOffset + 8));
            }

            return values;
        }

        private System.Windows.Point[] ReadVector2Accessor(int accessorIndex)
        {
            var accessor = _accessors[accessorIndex];
            var view = _bufferViews[accessor.GetProperty("bufferView").GetInt32()];
            var count = accessor.GetProperty("count").GetInt32();
            var offset = _binaryOffset + GetInt(view, "byteOffset") + GetInt(accessor, "byteOffset");
            var stride = GetInt(view, "byteStride");
            if (stride == 0)
            {
                stride = 8;
            }

            var values = new System.Windows.Point[count];
            for (var index = 0; index < count; index++)
            {
                var itemOffset = offset + index * stride;
                values[index] = new System.Windows.Point(ReadFloat(accessor, itemOffset), ReadFloat(accessor, itemOffset + 4));
            }

            return values;
        }

        private int[] ReadIndexAccessor(int accessorIndex)
        {
            var accessor = _accessors[accessorIndex];
            var view = _bufferViews[accessor.GetProperty("bufferView").GetInt32()];
            var count = accessor.GetProperty("count").GetInt32();
            var type = accessor.GetProperty("componentType").GetInt32();
            var width = type switch
            {
                5121 => 1,
                5123 => 2,
                5125 => 4,
                _ => throw new InvalidDataException($"Unsupported GLB index type: {type}.")
            };
            var offset = _binaryOffset + GetInt(view, "byteOffset") + GetInt(accessor, "byteOffset");
            var stride = GetInt(view, "byteStride");
            if (stride == 0)
            {
                stride = width;
            }

            var values = new int[count];
            for (var index = 0; index < count; index++)
            {
                var itemOffset = offset + index * stride;
                values[index] = width switch
                {
                    1 => _bytes[itemOffset],
                    2 => BitConverter.ToUInt16(_bytes, itemOffset),
                    _ => checked((int)BitConverter.ToUInt32(_bytes, itemOffset))
                };
            }

            return values;
        }

        private float ReadFloat(JsonElement accessor, int offset)
        {
            if (accessor.GetProperty("componentType").GetInt32() != 5126)
            {
                throw new InvalidDataException("The controller GLB has a non-float vertex accessor that this preview cannot load.");
            }

            return BitConverter.ToSingle(_bytes, offset);
        }

        private static int GetInt(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) ? value.GetInt32() : 0;

        private static NumericsVector ReadVector(JsonElement node, string property, NumericsVector fallback)
        {
            if (!node.TryGetProperty(property, out var value))
            {
                return fallback;
            }

            var items = value.EnumerateArray().Select(item => item.GetSingle()).ToArray();
            return new NumericsVector(items[0], items[1], items[2]);
        }

        private static NumericsVector Orient(NumericsVector point) => new(-point.X, point.Z, point.Y);

        private static NumericsVector NormalizeNormal(NumericsVector normal) =>
            normal.LengthSquared() > 1e-10f ? NumericsVector.Normalize(normal) : NumericsVector.UnitZ;

        private sealed record Fragment(
            string Name,
            NumericsVector Center,
            NumericsVector SourceCenter,
            float Width,
            float Height,
            float Depth,
            NumericsVector[] Positions,
            NumericsVector[] Normals,
            System.Windows.Point[] TextureCoordinates,
            int[] Indices,
            Material Material,
            int MaterialIndex);
    }

    private sealed class MovingPart(double pressDepth)
    {
        private readonly List<(TranslateTransform3D Transform, double Compensation)> _symbolTransforms = [];
        public TranslateTransform3D Transform { get; } = new();

        public void SetAmount(double amount)
        {
            var clamped = Math.Clamp(amount, 0, 1);
            Transform.OffsetZ = -pressDepth * clamped;
            foreach (var symbol in _symbolTransforms)
            {
                symbol.Transform.OffsetZ = pressDepth * symbol.Compensation * clamped;
            }
        }

        public void AttachSymbol(GeometryModel3D symbol, double compensation)
        {
            var transform = new TranslateTransform3D();
            symbol.Transform = transform;
            _symbolTransforms.Add((transform, Math.Clamp(compensation, 0, 1)));
        }

        public void SetStickOffset(double x, double y)
        {
            Transform.OffsetX = x;
            Transform.OffsetY = y;
        }
    }

    private enum ButtonSymbol
    {
        Triangle,
        Circle,
        Cross,
        Square,
        ArrowUp,
        ArrowDown,
        ArrowLeft,
        ArrowRight
    }
}
