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
/// Draws a settlement border as lines: along every edge, horizontal lines every few blocks in a band around
/// the player's height, and a post at every corner. The band follows the player up and down, so the border
/// is visible wherever they stand. Drawn like the selected block outline, with the wireframe shader.
/// </summary>
public class SettlementBorderRenderer : IRenderer
{
    // The band of lines, in blocks below and above the player's feet
    private const int BandBelow = 16;
    private const int BandAbove = 24;
    private const int LineSpacing = 4;
    private const float LineWidth = 2f;
    private static readonly Vec4f Color = new(1f, 0.55f, 0.1f, 1f);

    private readonly ICoreClientAPI capi;
    private readonly Matrixf mvMat = new();
    private MeshRef? meshRef;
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
        int n = Math.Min(p.Xs.Length, p.Zs.Length);
        if (n < 1) return;

        originX = p.Xs[0];
        originZ = p.Zs[0];
        int levels = (BandBelow + BandAbove) / LineSpacing + 1;
        // An open path, or one of 1 or 2 points, has no closing edge back to the first corner
        int edges = p.Open || n <= 2 ? n - 1 : n;
        int lines = edges * levels + n;

        var mesh = new MeshData();
        mesh.SetMode(EnumDrawMode.Lines);
        mesh.xyz = new float[lines * 2 * 3];
        mesh.Rgba = new byte[lines * 2 * 4];
        mesh.Indices = new int[lines * 2];

        for (int i = 0; i < edges; i++)
        {
            float x1 = (float)(p.Xs[i] - originX), z1 = (float)(p.Zs[i] - originZ);
            float x2 = (float)(p.Xs[(i + 1) % n] - originX), z2 = (float)(p.Zs[(i + 1) % n] - originZ);
            for (int level = 0; level < levels; level++)
            {
                float y = level * LineSpacing - BandBelow;
                AddLine(mesh, x1, y, z1, x2, y, z2);
            }
        }
        for (int i = 0; i < n; i++)
        {
            float x = (float)(p.Xs[i] - originX), z = (float)(p.Zs[i] - originZ);
            AddLine(mesh, x, -BandBelow, z, x, BandAbove, z);
        }

        mesh.Flags = new int[mesh.VerticesCount];
        for (int i = 0; i < mesh.Flags.Length; i++) mesh.Flags[i] = 256;
        meshRef = capi.Render.UploadMesh(mesh);
    }

    public void Hide()
    {
        meshRef?.Dispose();
        meshRef = null;
    }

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

        // Block coordinates are the corners of blocks, so the lines run along the blocks' edges
        double feetY = Math.Floor(entity.Pos.Y);
        mvMat.Identity().Set(capi.Render.CameraMatrixOrigin)
            .Translate(originX - entity.CameraPos.X, feetY - entity.CameraPos.Y, originZ - entity.CameraPos.Z);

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
