using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.Numerics;

// =========================================================
// GLUi - shared immediate-mode UI primitives used by every window in the app
// (main launcher window + the OpenGOAL-style game window). Provides solid
// rects with real alpha blending, the 5x7 pixel font (extended with the
// punctuation the logs actually contain), and text measurement for layout.
// Coordinates are top-left origin, +y down (the vertex shader flips y).
// =========================================================
public unsafe class GLUi : IDisposable
{
    private readonly GL gl;
    private uint program;
    private uint vao;
    private uint vbo;
    private uint textureProgram;
    private uint textureVao;
    private uint textureVbo;
    private int uScreenLoc;
    private int uAlphaLoc;
    private int uTextureScreenLoc;
    private int uTextureLoc;
    private float screenWidth;
    private float screenHeight;
    private float framebufferWidth;
    private float framebufferHeight;

    // Monospace metrics: 5 px glyph + 1 px gap, scaled.
    public const int GlyphW = 5;
    public const int GlyphH = 7;
    public const int Advance = 6;

    // Vertices staged per frame, flushed once per draw call batch.
    private readonly List<float> _verts = new();

    public GLUi(GL graphics, float width, float height)
    {
        gl = graphics;
        screenWidth = width;
        screenHeight = height;
        framebufferWidth = width;
        framebufferHeight = height;
        CreateUiProgram();

        vao = gl.GenVertexArray();
        vbo = gl.GenBuffer();

        gl.BindVertexArray(vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, (uint)(5 * sizeof(float)), (nint)0);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, (uint)(5 * sizeof(float)), (nint)(2 * sizeof(float)));
        gl.EnableVertexAttribArray(1);

        // Alpha blending so selection highlights / dim panels composite properly.
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

    }

    public void SetScreenSize(float w, float h)
    {
        screenWidth = w;
        screenHeight = h;
    }

    public void SetFramebufferSize(float w, float h)
    {
        if (w <= 0 || h <= 0) return;
        framebufferWidth = w;
        framebufferHeight = h;
    }

    public float ScreenWidth => screenWidth;
    public float ScreenHeight => screenHeight;

    private void CreateUiProgram()
    {
        string vs = @"#version 330 core
layout(location=0) in vec2 aPos;
layout(location=1) in vec3 aColor;
uniform vec2 uScreen;
out vec3 vColor;

void main(){
    vec2 p = aPos / uScreen * 2.0 - 1.0;
    p.y = -p.y;
    gl_Position = vec4(p,0,1);
    vColor = aColor;
}";
        string fs = @"#version 330 core
in vec3 vColor;
uniform float uAlpha;
out vec4 FragColor;
void main(){
    FragColor = vec4(vColor, uAlpha);
}";
        uint v = gl.CreateShader(ShaderType.VertexShader);
        gl.ShaderSource(v, vs);
        gl.CompileShader(v);
        uint f = gl.CreateShader(ShaderType.FragmentShader);
        gl.ShaderSource(f, fs);
        gl.CompileShader(f);
        program = gl.CreateProgram();
        gl.AttachShader(program, v);
        gl.AttachShader(program, f);
        gl.LinkProgram(program);
        gl.DeleteShader(v);
        gl.DeleteShader(f);
        uScreenLoc = gl.GetUniformLocation(program, "uScreen");
        uAlphaLoc = gl.GetUniformLocation(program, "uAlpha");
    }

    private void CreateTextureProgram()
    {
        string vs = @"#version 330 core
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aUv;
uniform vec2 uScreen;
out vec2 vUv;
void main(){
    vec2 p = aPos / uScreen * 2.0 - 1.0;
    p.y = -p.y;
    gl_Position = vec4(p,0,1);
    vUv = aUv;
}";
        string fs = @"#version 330 core
in vec2 vUv;
uniform sampler2D uTexture;
out vec4 FragColor;
void main(){ FragColor = vec4(texture(uTexture, vUv).rgb, 1.0); }";

        uint v = gl.CreateShader(ShaderType.VertexShader);
        gl.ShaderSource(v, vs);
        gl.CompileShader(v);
        uint f = gl.CreateShader(ShaderType.FragmentShader);
        gl.ShaderSource(f, fs);
        gl.CompileShader(f);
        textureProgram = gl.CreateProgram();
        gl.AttachShader(textureProgram, v);
        gl.AttachShader(textureProgram, f);
        gl.LinkProgram(textureProgram);
        gl.DeleteShader(v);
        gl.DeleteShader(f);

        uTextureScreenLoc = gl.GetUniformLocation(textureProgram, "uScreen");
        uTextureLoc = gl.GetUniformLocation(textureProgram, "uTexture");
        textureVao = gl.GenVertexArray();
        textureVbo = gl.GenBuffer();
        gl.BindVertexArray(textureVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, textureVbo);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, (uint)(4 * sizeof(float)), (nint)0);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, (uint)(4 * sizeof(float)), (nint)(2 * sizeof(float)));
        gl.EnableVertexAttribArray(1);
    }

    public void Begin()
    {
        gl.Viewport(0, 0, (uint)framebufferWidth, (uint)framebufferHeight);
        gl.ClearColor(0.05f, 0.065f, 0.095f, 1f);
        gl.Clear((uint)ClearBufferMask.ColorBufferBit);
        gl.UseProgram(program);
        gl.Uniform2(uScreenLoc, screenWidth, screenHeight);
    }

    private void Flush()
    {
        if (_verts.Count == 0) return;
        float[] snapshot = _verts.ToArray();
        fixed (float* p = snapshot)
        {
            gl.BindVertexArray(vao);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(snapshot.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
            gl.DrawArrays(GLEnum.Triangles, 0, (uint)(snapshot.Length / 5));
        }
        _verts.Clear();
    }

    private void Quad(float x, float y, float w, float h, Vector3 c)
    {
        _verts.Add(x);         _verts.Add(y);         _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);
        _verts.Add(x + w);     _verts.Add(y);         _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);
        _verts.Add(x + w);     _verts.Add(y + h);     _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);

        _verts.Add(x);         _verts.Add(y);         _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);
        _verts.Add(x + w);     _verts.Add(y + h);     _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);
        _verts.Add(x);         _verts.Add(y + h);     _verts.Add(c.X); _verts.Add(c.Y); _verts.Add(c.Z);
    }

    public void DrawRect(float x, float y, float w, float h, Vector3 color, float alpha = 1f)
    {
        gl.Uniform1(uAlphaLoc, alpha);
        Quad(x, y, w, h, color);
        Flush();
    }

    public void DrawTexture(uint texture, float x, float y, float w, float h)
    {
        if (textureProgram == 0)
            CreateTextureProgram();

        float[] vertices =
        {
            x,     y,     0f, 0f,
            x + w, y,     1f, 0f,
            x + w, y + h, 1f, 1f,
            x,     y,     0f, 0f,
            x + w, y + h, 1f, 1f,
            x,     y + h, 0f, 1f
        };

        Flush();
        gl.UseProgram(textureProgram);
        gl.Uniform2(uTextureScreenLoc, screenWidth, screenHeight);
        gl.Uniform1(uTextureLoc, 0);
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, texture);
        gl.BindVertexArray(textureVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, textureVbo);
        fixed (float* p = vertices)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertices.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
        gl.DrawArrays(GLEnum.Triangles, 0, 6);

        gl.UseProgram(program);
        gl.Uniform2(uScreenLoc, screenWidth, screenHeight);
    }

    public float TextWidth(string text, float scale) => text.Length * Advance * scale;

    public void DrawText(string text, float x, float y, float scale, Vector3 color, float alpha = 1f)
    {
        gl.Uniform1(uAlphaLoc, alpha);

        foreach (char c0 in text.ToUpperInvariant())
        {
            if (!Font5x7.Glyphs.TryGetValue(c0, out var g))
            {
                x += Advance * scale;
                continue;
            }

            int glyphColumns = Math.Min(GlyphW, g.Length);
            for (int col = 0; col < glyphColumns; col++)
            {
                byte bits = g[col];
                for (int row = 0; row < GlyphH; row++)
                {
                    if (((bits >> row) & 1) == 0) continue;

                    float px = x + col * scale;
                    float py = y + row * scale;

                    _verts.Add(px);            _verts.Add(py);            _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);
                    _verts.Add(px + scale);    _verts.Add(py);            _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);
                    _verts.Add(px + scale);    _verts.Add(py + scale);    _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);

                    _verts.Add(px);            _verts.Add(py);            _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);
                    _verts.Add(px + scale);    _verts.Add(py + scale);    _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);
                    _verts.Add(px);            _verts.Add(py + scale);    _verts.Add(color.X); _verts.Add(color.Y); _verts.Add(color.Z);
                }
            }

            x += Advance * scale;
        }

        Flush();
    }

    // Centered text helper used by buttons/headers.
    public void DrawTextCentered(string text, float cx, float y, float scale, Vector3 color, float alpha = 1f)
    {
        DrawText(text, cx - TextWidth(text, scale) * 0.5f, y, scale, color, alpha);
    }

    public void Dispose()
    {
        if (textureVbo != 0) gl.DeleteBuffer(textureVbo);
        if (textureVao != 0) gl.DeleteVertexArray(textureVao);
        if (textureProgram != 0) gl.DeleteProgram(textureProgram);
        if (vbo != 0) gl.DeleteBuffer(vbo);
        if (vao != 0) gl.DeleteVertexArray(vao);
        if (program != 0) gl.DeleteProgram(program);
        textureVbo = textureVao = textureProgram = vbo = vao = program = 0;
    }
}

// 5x7 pixel font, column-major, bit r = row r from the top. Extended with the
// punctuation the logs actually contain so text is readable instead of full of
// holes. Glyph arrays may be shorter than 5 columns (trailing blanks omitted).
public static class Font5x7
{
    public static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        {' ', new byte[]{0,0,0,0,0}},
        {'A', new byte[]{0x1E,0x05,0x05,0x1E,0}},
        {'B', new byte[]{0x1F,0x15,0x15,0x0A,0}},
        {'C', new byte[]{0x0E,0x11,0x11,0x11,0}},
        {'D', new byte[]{0x1F,0x11,0x11,0x0E,0}},
        {'E', new byte[]{0x1F,0x15,0x15,0x11,0}},
        {'F', new byte[]{0x1F,0x05,0x05,0x01,0}},
        {'G', new byte[]{0x0E,0x11,0x15,0x1D,0}},
        {'H', new byte[]{0x1F,0x04,0x04,0x1F,0}},
        {'I', new byte[]{0x11,0x1F,0x11,0}},
        {'J', new byte[]{0x08,0x10,0x10,0x0F,0}},
        {'K', new byte[]{0x1F,0x04,0x0A,0x11,0}},
        {'L', new byte[]{0x1F,0x10,0x10,0x10,0}},
        {'M', new byte[]{0x1F,0x02,0x04,0x02,0x1F}},
        {'N', new byte[]{0x1F,0x02,0x04,0x1F,0}},
        {'O', new byte[]{0x0E,0x11,0x11,0x0E,0}},
        {'P', new byte[]{0x1F,0x05,0x05,0x02,0}},
        {'Q', new byte[]{0x0E,0x11,0x19,0x1E,0}},
        {'R', new byte[]{0x1F,0x05,0x0D,0x12,0}},
        {'S', new byte[]{0x12,0x15,0x15,0x09,0}},
        {'T', new byte[]{0x01,0x1F,0x01,0}},
        {'U', new byte[]{0x0F,0x10,0x10,0x0F,0}},
        {'V', new byte[]{0x07,0x08,0x10,0x08,0x07}},
        {'W', new byte[]{0x1F,0x08,0x04,0x08,0x1F}},
        {'X', new byte[]{0x11,0x0A,0x04,0x0A,0x11}},
        {'Y', new byte[]{0x01,0x02,0x1C,0x02,0x01}},
        {'Z', new byte[]{0x11,0x19,0x15,0x13,0}},
        {'0', new byte[]{0x0E,0x11,0x11,0x0E,0}},
        {'1', new byte[]{0x12,0x1F,0x10,0}},
        {'2', new byte[]{0x19,0x15,0x15,0x12,0}},
        {'3', new byte[]{0x11,0x15,0x15,0x0A,0}},
        {'4', new byte[]{0x07,0x04,0x1F,0x04,0}},
        {'5', new byte[]{0x17,0x15,0x15,0x09,0}},
        {'6', new byte[]{0x0E,0x15,0x15,0x08,0}},
        {'7', new byte[]{0x01,0x19,0x05,0x03,0}},
        {'8', new byte[]{0x0A,0x15,0x15,0x0A,0}},
        {'9', new byte[]{0x02,0x15,0x15,0x0E,0}},
        {'-', new byte[]{0x04,0x04,0x04,0x04,0}},
        {'.', new byte[]{0,0x10,0,0}},
        {',', new byte[]{0x50,0x20,0}},
        {':', new byte[]{0x24,0,0}},
        {';', new byte[]{0x64,0x20,0}},
        {'/', new byte[]{0x20,0x10,0x08,0x04,0x02}},
        {'\\', new byte[]{0x02,0x04,0x08,0x10,0x20}},
        {'(', new byte[]{0x1C,0x22,0,0,0}},
        {')', new byte[]{0,0,0x22,0x1C,0}},
        {'[', new byte[]{0x3E,0x22,0x22,0x22,0x22}},
        {']', new byte[]{0x22,0x22,0x22,0x22,0x3E}},
        {'=', new byte[]{0x14,0,0,0x14,0}},
        {'+', new byte[]{0x08,0x08,0x3E,0x08,0x08}},
        {'*', new byte[]{0,0x11,0x0E,0x11,0}},
        {'%', new byte[]{0x63,0x10,0x08,0x67,0}},
        {'_', new byte[]{0x40,0x40,0x40,0x40,0x40}},
        {'<', new byte[]{0,0x10,0x14,0x22,0}},
        {'>', new byte[]{0,0x22,0x14,0x08,0}},
        {'!', new byte[]{0,0x5F,0,0}},
        {'?', new byte[]{0x0F,0x58,0x04,0x03,0}},
        {'#', new byte[]{0x14,0x7F,0x14,0x7F,0x14}},
        {'|', new byte[]{0,0,0x7F,0}},
        {'\'', new byte[]{0,0x03,0,0}},
        {'"', new byte[]{0,0x03,0,0x03,0}},
        {'@', new byte[]{0x1E,0x15,0x17,0x1D,0x0E,0}},
        {'&', new byte[]{0x1B,0x15,0x1B,0x02,0x15,0x08,0}}
    };
}