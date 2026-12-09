using System.Collections.Generic;
using System;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VSRPBridgeClient;

/// <summary>
/// Server to client: draw this settlement's border, replacing any shown. Corners in order, absolute block
/// coordinates. Open while a border is still being walked: the last corner isn't joined back to the first.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class ShowSettlementBorderPacket
{
    public string Name = "";
    // Open rather than Closed: protobuf-net leaves a false out, so a field that defaults to true would read wrong
    public bool Open;
    public double[] Xs = Array.Empty<double>();
    public double[] Zs = Array.Empty<double>();
}

/// <summary>Server to client: stop drawing the settlement border.</summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class HideSettlementBorderPacket
{
}

/// <summary>
/// Draws a settlement border as lines fixed in the world, so it can be used as a reference: along every edge,
/// horizontal lines every few blocks from the lowest surface block under that edge up to a little above its
/// highest one, and a post at every corner. Drawn like the selected block outline, with the wireframe shader.
/// The surface is only known where the client has the chunks, so while some of the border is out of range it
/// is looked at again every few seconds and redrawn when more of it is known.
/// </summary>
public class SettlementBorderRenderer : IRenderer
{
    // How far the lines reach above the highest surface block of an edge
    private const int AboveSurface = 16;
    // Used for an edge with no loaded chunks yet, around the player's feet when the border is shown
    private const int FallbackBelow = 16;
    private const int FallbackAbove = 24;
    private const int LineSpacing = 4;
    // Most surface samples taken along one edge; shorter edges are sampled at every block
    private const int MaxSamplesPerEdge = 1024;
    private const int RecheckMs = 3000;
    private const float LineWidth = 2f;
    private static readonly Vec4f Color = new(1f, 0.55f, 0.1f, 1f);

    private readonly ICoreClientAPI capi;
    private readonly Matrixf mvMat = new();
    private MeshRef? meshRef;
    private ShowSettlementBorderPacket? shown;
    private int fallbackFeetY;
    // How many surface samples were known when the mesh was built, and how many were taken in all
    private int knownSamples, totalSamples;
    private long recheckListener;
    // The mesh is built relative to this point, to keep its floats precise far from the world's origin
    private double originX, originZ;

    public double RenderOrder => 0.9;
    public int RenderRange => 9999;

    public SettlementBorderRenderer(ICoreClientAPI capi)
    {
        this.capi = capi;
        capi.Event.RegisterRenderer(this, EnumRenderStage.AfterFinalComposition, "vsrpbridgeclient-settlementborder");
    }

    public void Show(ShowSettlementBorderPacket p)
    {
        Hide();
        if (Math.Min(p.Xs.Length, p.Zs.Length) < 1) return;
        shown = p;
        fallbackFeetY = (int)Math.Floor(capi.World.Player?.Entity?.Pos.Y ?? capi.World.SeaLevel);
        Build();
        if (knownSamples < totalSamples) recheckListener = capi.Event.RegisterGameTickListener(_ => Recheck(), RecheckMs);
    }

    public void Hide()
    {
        if (recheckListener != 0) capi.Event.UnregisterGameTickListener(recheckListener);
        recheckListener = 0;
        shown = null;
        meshRef?.Dispose();
        meshRef = null;
    }

    // Redraws once more of the surface under the border is known, until all of it is
    private void Recheck()
    {
        if (shown == null) return;
        int knownBefore = knownSamples;
        CountKnownSamples(shown, out int known);
        if (known > knownBefore) Build();
        if (knownSamples >= totalSamples)
        {
            capi.Event.UnregisterGameTickListener(recheckListener);
            recheckListener = 0;
        }
    }

    private void CountKnownSamples(ShowSettlementBorderPacket p, out int known)
    {
        known = 0;
        int n = Math.Min(p.Xs.Length, p.Zs.Length);
        for (int i = 0; i < EdgeCount(p, n); i++)
            foreach (int h in SurfaceAlong(p.Xs[i], p.Zs[i], p.Xs[(i + 1) % n], p.Zs[(i + 1) % n]))
                if (h > 0) known++;
    }

    // An open path, or one of 1 or 2 points, has no closing edge back to the first corner
    private static int EdgeCount(ShowSettlementBorderPacket p, int n) => p.Open || n <= 2 ? n - 1 : n;

    /// <summary>The surface height at blocks along an edge, 0 where the chunk isn't loaded.</summary>
    private IEnumerable<int> SurfaceAlong(double x1, double z1, double x2, double z2)
    {
        double length = Math.Max(Math.Abs(x2 - x1), Math.Abs(z2 - z1));
        int steps = Math.Max(1, Math.Min(MaxSamplesPerEdge, (int)Math.Ceiling(length)));
        var accessor = capi.World.BlockAccessor;
        for (int s = 0; s <= steps; s++)
        {
            double t = (double)s / steps;
            int x = (int)Math.Floor(x1 + (x2 - x1) * t), z = (int)Math.Floor(z1 + (z2 - z1) * t);
            // The block the line runs past may be on either side of it, so the lower of the two counts
            int h = Lowest(accessor.GetRainMapHeightAt(x, z), accessor.GetRainMapHeightAt(x - 1, z - 1));
            yield return h;
        }
    }

    // The lower of two heights, where 0 is unknown
    private static int Lowest(int a, int b) => a <= 0 ? b : b <= 0 ? a : Math.Min(a, b);

    private void Build()
    {
        var p = shown!;
        int n = Math.Min(p.Xs.Length, p.Zs.Length);
        int edges = EdgeCount(p, n);
        originX = p.Xs[0];
        originZ = p.Zs[0];

        // The height range of every edge: from its lowest surface block to a little above its highest
        var bottoms = new int[Math.Max(edges, 0)];
        var tops = new int[Math.Max(edges, 0)];
        knownSamples = totalSamples = 0;
        for (int i = 0; i < edges; i++)
        {
            int low = int.MaxValue, high = int.MinValue;
            foreach (int h in SurfaceAlong(p.Xs[i], p.Zs[i], p.Xs[(i + 1) % n], p.Zs[(i + 1) % n]))
            {
                totalSamples++;
                if (h <= 0) continue;
                knownSamples++;
                low = Math.Min(low, h);
                high = Math.Max(high, h);
            }
            if (low == int.MaxValue) { low = fallbackFeetY - FallbackBelow; high = fallbackFeetY + FallbackAbove - AboveSurface; }
            bottoms[i] = low;
            tops[i] = high + AboveSurface;
        }

        var lines = new List<float>();
        for (int i = 0; i < edges; i++)
        {
            float x1 = (float)(p.Xs[i] - originX), z1 = (float)(p.Zs[i] - originZ);
            float x2 = (float)(p.Xs[(i + 1) % n] - originX), z2 = (float)(p.Zs[(i + 1) % n] - originZ);
            // At whole multiples of the spacing, so the lines of neighbouring edges meet at their corners
            for (int y = FloorTo(bottoms[i], LineSpacing); y <= tops[i]; y += LineSpacing)
                lines.AddRange(new[] { x1, y, z1, x2, y, z2 });
        }
        for (int i = 0; i < n; i++)
        {
            // A corner's post spans both of its edges
            int bottom = int.MaxValue, top = int.MinValue;
            foreach (int e in new[] { i - 1 < 0 ? (edges == n ? n - 1 : -1) : i - 1, i < edges ? i : -1 })
            {
                if (e < 0) continue;
                bottom = Math.Min(bottom, bottoms[e]);
                top = Math.Max(top, tops[e]);
            }
            if (bottom == int.MaxValue) { bottom = fallbackFeetY - FallbackBelow; top = fallbackFeetY + FallbackAbove; }
            float x = (float)(p.Xs[i] - originX), z = (float)(p.Zs[i] - originZ);
            lines.AddRange(new[] { x, FloorTo(bottom, LineSpacing), z, x, top, z });
        }

        int lineCount = lines.Count / 6;
        var mesh = new MeshData();
        mesh.SetMode(EnumDrawMode.Lines);
        mesh.xyz = new float[lineCount * 2 * 3];
        mesh.Rgba = new byte[lineCount * 2 * 4];
        mesh.Indices = new int[lineCount * 2];
        for (int l = 0; l < lineCount; l++)
        {
            int o = l * 6;
            AddLine(mesh, lines[o], lines[o + 1], lines[o + 2], lines[o + 3], lines[o + 4], lines[o + 5]);
        }
        mesh.Flags = new int[mesh.VerticesCount];
        for (int i = 0; i < mesh.Flags.Length; i++) mesh.Flags[i] = 256;

        meshRef?.Dispose();
        meshRef = capi.Render.UploadMesh(mesh);
    }

    private static int FloorTo(int value, int step) => (int)Math.Floor((double)value / step) * step;

    private static void AddLine(MeshData m, float x1, float y1, float z1, float x2, float y2, float z2)
    {
        int first = m.GetVerticesCount();
        LineMeshUtil.AddVertex(m, x1, y1, z1, -1);
        LineMeshUtil.AddVertex(m, x2, y2, z2, -1);
        m.Indices[m.IndicesCount++] = first;
        m.Indices[m.IndicesCount++] = first + 1;
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        var entity = capi.World.Player?.Entity;
        if (meshRef == null || entity == null) return;

        // The mesh's heights are world heights, so it stays where it is however the player moves
        mvMat.Identity().Set(capi.Render.CameraMatrixOrigin)
            .Translate(originX - entity.CameraPos.X, -entity.CameraPos.Y, originZ - entity.CameraPos.Z);

        IShaderProgram program = capi.Shader.GetProgram((int)EnumShaderProgram.Wireframe);
        program.Use();
        capi.Render.LineWidth = LineWidth;
        capi.Render.GLEnableDepthTest();
        capi.Render.GLDepthMask(on: false);
        capi.Render.GlToggleBlend(blend: true);
        program.Uniform("origin", 0f, 0f, 0f);
        program.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
        program.UniformMatrix("modelViewMatrix", mvMat.Values);
        program.Uniform("colorIn", Color);
        capi.Render.RenderMesh(meshRef);
        program.Stop();
        // The game's default, which WireframeCube also goes back to
        capi.Render.LineWidth = 1.6f;
        if (RuntimeEnv.OS == OS.Mac) capi.Render.GLDisableDepthTest();
        capi.Render.GLDepthMask(on: true);
    }

    public void Dispose()
    {
        Hide();
        capi.Event.UnregisterRenderer(this, EnumRenderStage.AfterFinalComposition);
    }
}
