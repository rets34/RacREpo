#ifndef RA_PS2_GS_RUNTIME_H
#define RA_PS2_GS_RUNTIME_H

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

typedef uint64_t ra_u64;

#define RA_GS_VRAM_SIZE (4u * 1024u * 1024u)
#define RA_GS_WIDTH 640u
#define RA_GS_HEIGHT 448u
#define RA_VIF1_STREAM_CAP (16u * 1024u * 1024u)

static u8 g_ra_gs_vram[RA_GS_VRAM_SIZE];
static ra_u64 g_ra_gs_regs[128];
static u32 g_ra_dma_gif[4];
static u32 g_ra_dma_vif1[4];
static u8 g_ra_vu1_micro[16u * 1024u];
static u8 g_ra_vu1_data[16u * 1024u];
static u8 g_ra_vif1_stream[RA_VIF1_STREAM_CAP];
static u32 g_ra_vif1_stream_len;
static u32 g_ra_vif1_cycle = 0x101u;
static u32 g_ra_vif1_mode;
static u32 g_ra_vif1_mask;
static u32 g_ra_vif1_row[4];
static u32 g_ra_vif1_col[4];
static u32 g_ra_vif1_base;
static u32 g_ra_vif1_offset;
static u32 g_ra_vif1_tops;
static u32 g_ra_vu1_tpc;
static u32 g_ra_gif_pending;
static u32 g_ra_gif_nreg;
static u32 g_ra_gif_index;
static u32 g_ra_gif_mode;
static u32 g_ra_gif_reg[16];
static u32 g_ra_gif_image_warned;
static u32 g_ra_gif_tag_eop;
static u32 g_ra_gif_eop;
static u32 g_ra_gs_transfer_pixel;
static u32 g_ra_gs_transfer_warned;
static u32 g_ra_gs_prim;
static u32 g_ra_gs_rgba;
static int32_t g_ra_gs_ofx, g_ra_gs_ofy;
static int32_t g_ra_gs_sx0, g_ra_gs_sy0;
static int32_t g_ra_gs_sx1 = (int32_t)RA_GS_WIDTH - 1;
static int32_t g_ra_gs_sy1 = (int32_t)RA_GS_HEIGHT - 1;
static int32_t g_ra_gs_vx[3], g_ra_gs_vy[3];
static u32 g_ra_gs_vc[3], g_ra_gs_vcount;
static float g_ra_gs_vs[3], g_ra_gs_vt[3], g_ra_gs_vq[3];
static float g_ra_gs_s, g_ra_gs_t, g_ra_gs_q = 1.0f, g_ra_gs_u, g_ra_gs_v;
static u32 g_ra_gs_bad_texture;
static u32 g_ra_gs_dirty;
static u32 g_ra_gs_bad_psm;
static clock_t g_ra_gs_last_frame;

static u32 load_u32(u32 addr);
static int RaDmaWrite(u32 addr, u32 value);
static int RaVu1Run(u32 start);

static u32 RaGsFrameBase(void)
{
    return (u32)(g_ra_gs_regs[0x4Cu] & 0x1FFu) * 8192u;
}

static u32 RaGsFrameStride(void)
{
    u32 width = (u32)((g_ra_gs_regs[0x4Cu] >> 16) & 0x3Fu) * 64u;
    return width ? width : RA_GS_WIDTH;
}

static u32 RaGsAddress32(u32 x, u32 y, u32 stride)
{
    static const u8 block[4][8] = {
        {0, 1, 4, 5, 16, 17, 20, 21},
        {2, 3, 6, 7, 18, 19, 22, 23},
        {8, 9, 12, 13, 24, 25, 28, 29},
        {10, 11, 14, 15, 26, 27, 30, 31}
    };
    static const u8 column[2][8] = {
        {0, 1, 4, 5, 8, 9, 12, 13},
        {2, 3, 6, 7, 10, 11, 14, 15}
    };
    u32 pages_per_row = (stride + 63u) / 64u;
    u32 page = (y / 32u) * pages_per_row + x / 64u;
    u32 block_index = block[(y >> 3) & 3u][(x >> 3) & 7u];
    u32 word = ((y & 7u) >> 1) * 16u + column[y & 1u][x & 7u];
    return page * 8192u + block_index * 256u + word * 4u;
}

static void RaGsPutPixel(int32_t x, int32_t y, u32 rgba)
{
    if (x < g_ra_gs_sx0 || x > g_ra_gs_sx1 ||
        y < g_ra_gs_sy0 || y > g_ra_gs_sy1 ||
        x < 0 || y < 0 || x >= (int32_t)RA_GS_WIDTH || y >= (int32_t)RA_GS_HEIGHT)
        return;

    u32 psm = (u32)((g_ra_gs_regs[0x4Cu] >> 24) & 0x3Fu);
    if (psm != 0u)
    {
        if (!g_ra_gs_bad_psm)
        {
            fprintf(stderr, "[GS] unsupported framebuffer PSM %u (only PSMCT32 is implemented)\n", psm);
            g_ra_gs_bad_psm = 1u;
        }
        return;
    }

    u32 address = (RaGsFrameBase() + RaGsAddress32((u32)x, (u32)y, RaGsFrameStride())) %
                  RA_GS_VRAM_SIZE;
    g_ra_gs_vram[address] = (u8)rgba;
    g_ra_gs_vram[(address + 1u) % RA_GS_VRAM_SIZE] = (u8)(rgba >> 8);
    g_ra_gs_vram[(address + 2u) % RA_GS_VRAM_SIZE] = (u8)(rgba >> 16);
    g_ra_gs_vram[(address + 3u) % RA_GS_VRAM_SIZE] = (u8)(rgba >> 24);
    g_ra_gs_dirty = 1u;
}

static void RaGsDrawLine(int32_t x0, int32_t y0, int32_t x1, int32_t y1, u32 color)
{
    int32_t dx = abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
    int32_t dy = -abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
    int32_t err = dx + dy;
    for (;;)
    {
        RaGsPutPixel(x0, y0, color);
        if (x0 == x1 && y0 == y1) break;
        int32_t e2 = err * 2;
        if (e2 >= dy) { err += dy; x0 += sx; }
        if (e2 <= dx) { err += dx; y0 += sy; }
    }
}

static void RaGsDrawTriangle(int32_t x0, int32_t y0, int32_t x1, int32_t y1,
                             int32_t x2, int32_t y2, u32 color)
{
    int32_t min_x = x0 < x1 ? x0 : x1, max_x = x0 > x1 ? x0 : x1;
    int32_t min_y = y0 < y1 ? y0 : y1, max_y = y0 > y1 ? y0 : y1;
    if (x2 < min_x) min_x = x2;
    if (x2 > max_x) max_x = x2;
    if (y2 < min_y) min_y = y2;
    if (y2 > max_y) max_y = y2;
    if (min_x < g_ra_gs_sx0) min_x = g_ra_gs_sx0;
    if (max_x > g_ra_gs_sx1) max_x = g_ra_gs_sx1;
    if (min_y < g_ra_gs_sy0) min_y = g_ra_gs_sy0;
    if (max_y > g_ra_gs_sy1) max_y = g_ra_gs_sy1;
    if (min_x < 0) min_x = 0;
    if (min_y < 0) min_y = 0;
    if (max_x >= (int32_t)RA_GS_WIDTH) max_x = (int32_t)RA_GS_WIDTH - 1;
    if (max_y >= (int32_t)RA_GS_HEIGHT) max_y = (int32_t)RA_GS_HEIGHT - 1;
    int64_t area = (int64_t)(x1 - x0) * (y2 - y0) - (int64_t)(y1 - y0) * (x2 - x0);
    if (area == 0) return;

    for (int32_t y = min_y; y <= max_y; y++)
        for (int32_t x = min_x; x <= max_x; x++)
        {
            int64_t a = (int64_t)(x1 - x0) * (y - y0) - (int64_t)(y1 - y0) * (x - x0);
            int64_t b = (int64_t)(x2 - x1) * (y - y1) - (int64_t)(y2 - y1) * (x - x1);
            int64_t c = (int64_t)(x0 - x2) * (y - y2) - (int64_t)(y0 - y2) * (x - x2);
            if ((area > 0 && a >= 0 && b >= 0 && c >= 0) ||
                (area < 0 && a <= 0 && b <= 0 && c <= 0))
                RaGsPutPixel(x, y, color);
        }
}

static int32_t RaGsFloor(float value)
{
    int32_t integer = (int32_t)value;
    return (float)integer > value ? integer - 1 : integer;
}

static u32 RaGsTextureSample(float s, float t)
{
    ra_u64 tex0 = g_ra_gs_regs[0x06u];
    ra_u64 clamp = g_ra_gs_regs[0x08u];
    u32 psm = (u32)((tex0 >> 20) & 0x3Fu);
    u32 width = 1u << ((tex0 >> 26) & 0xFu);
    u32 height = 1u << ((tex0 >> 30) & 0xFu);
    u32 stride = (u32)((tex0 >> 14) & 0x3Fu) * 64u;
    u32 base = (u32)(tex0 & 0x3FFFu) * 256u;
    int32_t u = RaGsFloor(s);
    int32_t v = RaGsFloor(t);
    u32 wms = (u32)(clamp & 3u);
    u32 wmt = (u32)((clamp >> 2) & 3u);

    if (!width || !height || psm != 0u)
    {
        if (!g_ra_gs_bad_texture)
        {
            fprintf(stderr, "[GS] textured draw unsupported PSM %u (PSMCT32 only)\n", psm);
            g_ra_gs_bad_texture = 1u;
        }
        return 0xFFFFFFFFu;
    }
    if (stride == 0u) stride = width;
    if (wms == 0u) u = (int32_t)((u32)u & (width - 1u));
    else if (wms == 1u)
    {
        if (u < 0) u = 0;
        if (u >= (int32_t)width) u = (int32_t)width - 1;
    }
    else if (wms == 2u)
    {
        u32 minimum = (u32)((clamp >> 4) & 0x3FFu);
        u32 maximum = (u32)((clamp >> 14) & 0x3FFu);
        if (u < (int32_t)minimum) u = (int32_t)minimum;
        if (u > (int32_t)maximum) u = (int32_t)maximum;
    }
    else
    {
        u32 mask = (u32)((clamp >> 4) & 0x3FFu);
        u32 fixed = (u32)((clamp >> 14) & 0x3FFu);
        u = (int32_t)(((u32)u & mask) | fixed);
    }

    if (wmt == 0u) v = (int32_t)((u32)v & (height - 1u));
    else if (wmt == 1u)
    {
        if (v < 0) v = 0;
        if (v >= (int32_t)height) v = (int32_t)height - 1;
    }
    else if (wmt == 2u)
    {
        u32 minimum = (u32)((clamp >> 24) & 0x3FFu);
        u32 maximum = (u32)((clamp >> 34) & 0x3FFu);
        if (v < (int32_t)minimum) v = (int32_t)minimum;
        if (v > (int32_t)maximum) v = (int32_t)maximum;
    }
    else
    {
        u32 mask = (u32)((clamp >> 24) & 0x3FFu);
        u32 fixed = (u32)((clamp >> 34) & 0x3FFu);
        v = (int32_t)(((u32)v & mask) | fixed);
    }

    u32 address = (base + RaGsAddress32((u32)u, (u32)v, stride)) % RA_GS_VRAM_SIZE;
    return (u32)g_ra_gs_vram[address] |
           ((u32)g_ra_gs_vram[(address + 1u) % RA_GS_VRAM_SIZE] << 8) |
           ((u32)g_ra_gs_vram[(address + 2u) % RA_GS_VRAM_SIZE] << 16) |
           ((u32)g_ra_gs_vram[(address + 3u) % RA_GS_VRAM_SIZE] << 24);
}

static u32 RaGsShadeTexture(u32 texture, u32 color)
{
    u32 tfx = (u32)((g_ra_gs_regs[0x06u] >> 35) & 3u);
    u32 tcc = (u32)((g_ra_gs_regs[0x06u] >> 34) & 1u);
    if (tfx == 1u) return tcc ? texture : ((texture & 0x00FFFFFFu) | (color & 0xFF000000u));
    if (tfx > 1u) return texture;
    u32 result = 0u;
    for (u32 shift = 0u; shift < 32u; shift += 8u)
    {
        u32 a = (texture >> shift) & 0xFFu;
        u32 b = (color >> shift) & 0xFFu;
        u32 channel = shift == 24u && !tcc ? b : (a * b + 64u) / 128u;
        if (channel > 255u) channel = 255u;
        result |= channel << shift;
    }
    return result;
}

static void RaGsDrawTexturedTriangle(int32_t x0, int32_t y0, int32_t x1, int32_t y1,
                                     int32_t x2, int32_t y2, u32 color)
{
    int32_t min_x = x0 < x1 ? x0 : x1, max_x = x0 > x1 ? x0 : x1;
    int32_t min_y = y0 < y1 ? y0 : y1, max_y = y0 > y1 ? y0 : y1;
    if (x2 < min_x) min_x = x2;
    if (x2 > max_x) max_x = x2;
    if (y2 < min_y) min_y = y2;
    if (y2 > max_y) max_y = y2;
    if (min_x < g_ra_gs_sx0) min_x = g_ra_gs_sx0;
    if (max_x > g_ra_gs_sx1) max_x = g_ra_gs_sx1;
    if (min_y < g_ra_gs_sy0) min_y = g_ra_gs_sy0;
    if (max_y > g_ra_gs_sy1) max_y = g_ra_gs_sy1;
    if (min_x < 0) min_x = 0;
    if (min_y < 0) min_y = 0;
    if (max_x >= (int32_t)RA_GS_WIDTH) max_x = (int32_t)RA_GS_WIDTH - 1;
    if (max_y >= (int32_t)RA_GS_HEIGHT) max_y = (int32_t)RA_GS_HEIGHT - 1;
    int64_t area = (int64_t)(x1 - x0) * (y2 - y0) - (int64_t)(y1 - y0) * (x2 - x0);
    if (area == 0) return;

    for (int32_t y = min_y; y <= max_y; y++)
        for (int32_t x = min_x; x <= max_x; x++)
        {
            int64_t e0 = (int64_t)(x1 - x0) * (y - y0) - (int64_t)(y1 - y0) * (x - x0);
            int64_t e1 = (int64_t)(x2 - x1) * (y - y1) - (int64_t)(y2 - y1) * (x - x1);
            int64_t e2 = (int64_t)(x0 - x2) * (y - y2) - (int64_t)(y0 - y2) * (x - x2);
            if (!((area > 0 && e0 >= 0 && e1 >= 0 && e2 >= 0) ||
                  (area < 0 && e0 <= 0 && e1 <= 0 && e2 <= 0)))
                continue;

            float w0 = (float)e1 / (float)area;
            float w1 = (float)e2 / (float)area;
            float w2 = (float)e0 / (float)area;
            float s = w0 * g_ra_gs_vs[0] + w1 * g_ra_gs_vs[1] + w2 * g_ra_gs_vs[2];
            float t = w0 * g_ra_gs_vt[0] + w1 * g_ra_gs_vt[1] + w2 * g_ra_gs_vt[2];
            if ((g_ra_gs_prim & (1u << 8)) == 0u)
            {
                float q = w0 * g_ra_gs_vq[0] + w1 * g_ra_gs_vq[1] + w2 * g_ra_gs_vq[2];
                if (q != 0.0f) { s /= q; t /= q; }
            }
            u32 interpolated_color = 0u;
            for (u32 shift = 0u; shift < 32u; shift += 8u)
            {
                float channel = w0 * (float)((g_ra_gs_vc[0] >> shift) & 0xFFu) +
                                w1 * (float)((g_ra_gs_vc[1] >> shift) & 0xFFu) +
                                w2 * (float)((g_ra_gs_vc[2] >> shift) & 0xFFu);
                u32 value = channel < 0.0f ? 0u : (channel > 255.0f ? 255u : (u32)channel);
                interpolated_color |= value << shift;
            }
            u32 texture = RaGsTextureSample(s, t);
            u32 shaded = RaGsShadeTexture(texture, interpolated_color);
            RaGsPutPixel(x, y, shaded);
        }
    (void)color;
}

static void RaGsPresent(int force)
{
    static const char alphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    static u8 rgba[RA_GS_WIDTH * RA_GS_HEIGHT * 4u];
    static char encoded[(RA_GS_WIDTH * RA_GS_HEIGHT * 4u + 2u) / 3u * 4u + 1u];
    if (!g_ra_gs_dirty) return;
    clock_t now = clock();
    if (!force && g_ra_gs_last_frame != 0 &&
        (double)(now - g_ra_gs_last_frame) / CLOCKS_PER_SEC < 0.05)
        return;

    u32 width = RaGsFrameStride();
    if (width > RA_GS_WIDTH) width = RA_GS_WIDTH;
    for (u32 y = 0; y < RA_GS_HEIGHT; y++)
        for (u32 x = 0; x < RA_GS_WIDTH; x++)
        {
            u32 dst = (y * RA_GS_WIDTH + x) * 4u;
            u32 src = (RaGsFrameBase() + RaGsAddress32(x, y, width)) % RA_GS_VRAM_SIZE;
            if (x >= width)
            {
                rgba[dst] = rgba[dst + 1u] = rgba[dst + 2u] = 0;
                rgba[dst + 3u] = 255;
            }
            else
            {
                rgba[dst] = g_ra_gs_vram[src];
                rgba[dst + 1u] = g_ra_gs_vram[(src + 1u) % RA_GS_VRAM_SIZE];
                rgba[dst + 2u] = g_ra_gs_vram[(src + 2u) % RA_GS_VRAM_SIZE];
                rgba[dst + 3u] = g_ra_gs_vram[(src + 3u) % RA_GS_VRAM_SIZE];
            }
        }

    u32 len = sizeof(rgba), out = 0;
    for (u32 i = 0; i < len; i += 3u)
    {
        u32 remain = len - i;
        u32 value = ((u32)rgba[i] << 16) |
                    ((remain > 1u ? (u32)rgba[i + 1u] : 0u) << 8) |
                    (remain > 2u ? (u32)rgba[i + 2u] : 0u);
        encoded[out++] = alphabet[(value >> 18) & 63u];
        encoded[out++] = alphabet[(value >> 12) & 63u];
        encoded[out++] = remain > 1u ? alphabet[(value >> 6) & 63u] : '=';
        encoded[out++] = remain > 2u ? alphabet[value & 63u] : '=';
    }
    encoded[out] = '\0';
    printf("[FRAME] %u %u %s\n", RA_GS_WIDTH, RA_GS_HEIGHT, encoded);
    fflush(stdout);
    g_ra_gs_dirty = 0u;
    g_ra_gs_last_frame = now;
}

static void RaGsSubmitVertex(ra_u64 value)
{
    int32_t x = ((int32_t)(int16_t)(value & 0xFFFFu) - g_ra_gs_ofx) >> 4;
    int32_t y = ((int32_t)(int16_t)((value >> 32) & 0xFFFFu) - g_ra_gs_ofy) >> 4;
    u32 prim = g_ra_gs_prim & 7u;

    if (prim == 0u)
    {
        if (g_ra_gs_prim & (1u << 4))
            RaGsPutPixel(x, y, RaGsShadeTexture(
                RaGsTextureSample((g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s,
                                  (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t),
                g_ra_gs_rgba));
        else
            RaGsPutPixel(x, y, g_ra_gs_rgba);
    }
    else if (prim == 1u || prim == 2u)
    {
        if (g_ra_gs_vcount == 0u)
        {
            g_ra_gs_vx[0] = x; g_ra_gs_vy[0] = y; g_ra_gs_vc[0] = g_ra_gs_rgba;
            g_ra_gs_vs[0] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
            g_ra_gs_vt[0] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
            g_ra_gs_vq[0] = g_ra_gs_q;
            g_ra_gs_vcount = 1u;
        }
        else
        {
            RaGsDrawLine(g_ra_gs_vx[0], g_ra_gs_vy[0], x, y, g_ra_gs_vc[0]);
            if (prim == 1u) g_ra_gs_vcount = 0u;
            else
            {
                g_ra_gs_vx[0] = x; g_ra_gs_vy[0] = y; g_ra_gs_vc[0] = g_ra_gs_rgba;
            }
        }
    }
    else if (prim == 3u || prim == 4u || prim == 5u)
    {
        if (g_ra_gs_vcount < 2u)
        {
            u32 i = g_ra_gs_vcount++;
            g_ra_gs_vx[i] = x; g_ra_gs_vy[i] = y; g_ra_gs_vc[i] = g_ra_gs_rgba;
            g_ra_gs_vs[i] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
            g_ra_gs_vt[i] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
            g_ra_gs_vq[i] = g_ra_gs_q;
        }
        else
        {
            u32 a = prim == 5u ? 0u : 0u;
            u32 b = 1u;
            g_ra_gs_vx[2] = x; g_ra_gs_vy[2] = y; g_ra_gs_vc[2] = g_ra_gs_rgba;
            g_ra_gs_vs[2] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
            g_ra_gs_vt[2] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
            g_ra_gs_vq[2] = g_ra_gs_q;
            if (g_ra_gs_prim & (1u << 4))
                RaGsDrawTexturedTriangle(g_ra_gs_vx[a], g_ra_gs_vy[a],
                                         g_ra_gs_vx[b], g_ra_gs_vy[b], x, y, g_ra_gs_vc[a]);
            else
                RaGsDrawTriangle(g_ra_gs_vx[a], g_ra_gs_vy[a], g_ra_gs_vx[b], g_ra_gs_vy[b],
                                 x, y, g_ra_gs_vc[a]);
            if (prim == 3u) g_ra_gs_vcount = 0u;
            else
            {
                if (prim == 4u)
                {
                    g_ra_gs_vx[0] = g_ra_gs_vx[1];
                    g_ra_gs_vy[0] = g_ra_gs_vy[1];
                    g_ra_gs_vc[0] = g_ra_gs_vc[1];
                    g_ra_gs_vs[0] = g_ra_gs_vs[1];
                    g_ra_gs_vt[0] = g_ra_gs_vt[1];
                    g_ra_gs_vq[0] = g_ra_gs_vq[1];
                }
                g_ra_gs_vx[1] = x; g_ra_gs_vy[1] = y; g_ra_gs_vc[1] = g_ra_gs_rgba;
                g_ra_gs_vs[1] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
                g_ra_gs_vt[1] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
                g_ra_gs_vq[1] = g_ra_gs_q;
                g_ra_gs_vcount = 2u;
            }
        }
    }
    else if (prim == 6u)
    {
        if (g_ra_gs_vcount == 0u)
        {
            g_ra_gs_vx[0] = x; g_ra_gs_vy[0] = y; g_ra_gs_vc[0] = g_ra_gs_rgba;
            g_ra_gs_vs[0] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
            g_ra_gs_vt[0] = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
            g_ra_gs_vq[0] = g_ra_gs_q;
            g_ra_gs_vcount = 1u;
        }
        else
        {
            int32_t x0 = g_ra_gs_vx[0] < x ? g_ra_gs_vx[0] : x;
            int32_t x1 = g_ra_gs_vx[0] > x ? g_ra_gs_vx[0] : x;
            int32_t y0 = g_ra_gs_vy[0] < y ? g_ra_gs_vy[0] : y;
            int32_t y1 = g_ra_gs_vy[0] > y ? g_ra_gs_vy[0] : y;
            if (x1 - x0 > 4096) x1 = x0 + 4096;
            if (y1 - y0 > 4096) y1 = y0 + 4096;
            if (g_ra_gs_prim & (1u << 4))
            {
                float u0 = g_ra_gs_vs[0], v0 = g_ra_gs_vt[0];
                float u1 = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_u : g_ra_gs_s;
                float v1 = (g_ra_gs_prim & (1u << 8)) ? g_ra_gs_v : g_ra_gs_t;
                u32 color0 = g_ra_gs_vc[0], color1 = g_ra_gs_rgba;
                float q0 = g_ra_gs_vq[0], q1 = g_ra_gs_q;
                g_ra_gs_vx[0] = x0; g_ra_gs_vy[0] = y0; g_ra_gs_vs[0] = u0; g_ra_gs_vt[0] = v0; g_ra_gs_vq[0] = q0; g_ra_gs_vc[0] = color0;
                g_ra_gs_vx[1] = x1; g_ra_gs_vy[1] = y0; g_ra_gs_vs[1] = u1; g_ra_gs_vt[1] = v0; g_ra_gs_vq[1] = q1; g_ra_gs_vc[1] = color1;
                g_ra_gs_vx[2] = x0; g_ra_gs_vy[2] = y1; g_ra_gs_vs[2] = u0; g_ra_gs_vt[2] = v1; g_ra_gs_vq[2] = q1; g_ra_gs_vc[2] = color1;
                RaGsDrawTexturedTriangle(x0, y0, x1, y0, x0, y1, color0);
                g_ra_gs_vx[0] = x0; g_ra_gs_vy[0] = y1; g_ra_gs_vs[0] = u0; g_ra_gs_vt[0] = v1; g_ra_gs_vq[0] = q1; g_ra_gs_vc[0] = color1;
                g_ra_gs_vx[1] = x1; g_ra_gs_vy[1] = y0; g_ra_gs_vs[1] = u1; g_ra_gs_vt[1] = v0; g_ra_gs_vq[1] = q1; g_ra_gs_vc[1] = color1;
                g_ra_gs_vx[2] = x1; g_ra_gs_vy[2] = y1; g_ra_gs_vs[2] = u1; g_ra_gs_vt[2] = v1; g_ra_gs_vq[2] = q1; g_ra_gs_vc[2] = color1;
                RaGsDrawTexturedTriangle(x0, y1, x1, y0, x1, y1, color1);
            }
            else
                for (int32_t py = y0; py <= y1; py++)
                    for (int32_t px = x0; px <= x1; px++)
                        RaGsPutPixel(px, py, g_ra_gs_vc[0]);
            g_ra_gs_vcount = 0u;
        }
    }
    RaGsPresent(0);
}

static void RaGsImageHalf(ra_u64 value);

static void RaGsWriteRegister(u32 reg, ra_u64 value)
{
    reg &= 0x7Fu;
    g_ra_gs_regs[reg] = value;
    if (reg == 0x00u) { g_ra_gs_prim = (u32)value; g_ra_gs_vcount = 0u; }
    else if (reg == 0x01u)
    {
        union { u32 bits; float value; } q;
        g_ra_gs_rgba = (u32)value;
        q.bits = (u32)(value >> 32);
        g_ra_gs_q = q.value;
    }
    else if (reg == 0x02u)
    {
        union { u32 bits; float value; } s, t;
        s.bits = (u32)value;
        t.bits = (u32)(value >> 32);
        g_ra_gs_s = s.value;
        g_ra_gs_t = t.value;
    }
    else if (reg == 0x03u)
    {
        g_ra_gs_u = (float)(value & 0x3FFFu) / 16.0f;
        g_ra_gs_v = (float)((value >> 16) & 0x3FFFu) / 16.0f;
    }
    else if (reg == 0x04u || reg == 0x05u) RaGsSubmitVertex(value);
    else if (reg == 0x18u)
    {
        g_ra_gs_ofx = (int32_t)(value & 0xFFFFu);
        g_ra_gs_ofy = (int32_t)((value >> 32) & 0xFFFFu);
    }
    else if (reg == 0x40u)
    {
        g_ra_gs_sx0 = (int32_t)(value & 0x7FFu);
        g_ra_gs_sx1 = (int32_t)((value >> 16) & 0x7FFu);
        g_ra_gs_sy0 = (int32_t)((value >> 32) & 0x7FFu);
        g_ra_gs_sy1 = (int32_t)((value >> 48) & 0x7FFu);
    }
    else if (reg == 0x53u)
    {
        g_ra_gs_transfer_pixel = 0u;
        g_ra_gs_transfer_warned = 0u;
    }
    else if (reg == 0x54u)
        RaGsImageHalf(value);
}

static void RaGsWriteImagePixel(u32 pixel, u32 bits_per_pixel)
{
    ra_u64 blt = g_ra_gs_regs[0x50u];
    ra_u64 trxpos = g_ra_gs_regs[0x51u];
    ra_u64 trxreg = g_ra_gs_regs[0x52u];
    u32 width = (u32)(trxreg & 0xFFFu);
    u32 height = (u32)((trxreg >> 32) & 0xFFFu);
    u32 count = width * height;
    if (!width || !height || g_ra_gs_transfer_pixel >= count) return;

    u32 destination_x = (u32)((trxpos >> 32) & 0x7FFu) + g_ra_gs_transfer_pixel % width;
    u32 destination_y = (u32)((trxpos >> 48) & 0x7FFu) + g_ra_gs_transfer_pixel / width;
    destination_x &= 0x7FFu;
    destination_y &= 0x7FFu;
    u32 base = (u32)((blt >> 32) & 0x3FFFu) * 256u;
    u32 stride = (u32)((blt >> 48) & 0x3Fu) * 64u;
    if (!stride) stride = width;
    u32 psm = (u32)((blt >> 56) & 0x3Fu);
    u32 address;
    if (psm == 0u)
        address = (base + RaGsAddress32(destination_x, destination_y, stride)) % RA_GS_VRAM_SIZE;
    else if (bits_per_pixel == 4u)
        address = (base + (destination_y * stride + destination_x) / 2u) % RA_GS_VRAM_SIZE;
    else
        address = (base + (destination_y * stride + destination_x) * (bits_per_pixel / 8u)) %
                  RA_GS_VRAM_SIZE;

    if (bits_per_pixel == 32u)
    {
        u32 bytes_to_write = psm == 0x01u ? 3u : 4u;
        for (u32 i = 0; i < bytes_to_write; i++)
            g_ra_gs_vram[(address + i) % RA_GS_VRAM_SIZE] = (u8)(pixel >> (i * 8u));
    }
    else if (bits_per_pixel == 16u)
    {
        g_ra_gs_vram[address] = (u8)pixel;
        g_ra_gs_vram[(address + 1u) % RA_GS_VRAM_SIZE] = (u8)(pixel >> 8);
    }
    else if (bits_per_pixel == 8u)
        g_ra_gs_vram[address] = (u8)pixel;
    else
    {
        u8 old = g_ra_gs_vram[address];
        g_ra_gs_vram[address] = (destination_x & 1u)
            ? (u8)((old & 0x0Fu) | ((pixel & 0x0Fu) << 4))
            : (u8)((old & 0xF0u) | (pixel & 0x0Fu));
    }
    g_ra_gs_transfer_pixel++;
}

static void RaGsImageBits(ra_u64 lo, ra_u64 hi, u32 bit_count)
{
    ra_u64 blt = g_ra_gs_regs[0x50u];
    u32 psm = (u32)((blt >> 56) & 0x3Fu);
    if ((g_ra_gs_regs[0x53u] & 3u) != 0u)
    {
        if (!g_ra_gs_transfer_warned)
        {
            fprintf(stderr, "[GS] IMAGE transfer direction is not GIF-to-VRAM\n");
            g_ra_gs_transfer_warned = 1u;
        }
        return;
    }

    u32 bits = psm == 0x00u || psm == 0x01u ? 32u :
               psm == 0x02u || psm == 0x0Au ? 16u :
               psm == 0x13u ? 8u : psm == 0x14u ? 4u : 0u;
    if (!bits)
    {
        if (!g_ra_gs_transfer_warned)
        {
            fprintf(stderr, "[GS] unsupported IMAGE destination PSM 0x%02X\n", psm);
            g_ra_gs_transfer_warned = 1u;
        }
        return;
    }
    for (u32 bit = 0; bit < bit_count; bit += bits)
    {
        ra_u64 source = bit < 64u ? lo : hi;
        u32 shift = bit & 63u;
        u32 pixel = (u32)(source >> shift);
        if (bits < 32u) pixel &= (1u << bits) - 1u;
        RaGsWriteImagePixel(pixel, bits);
    }
}

static void RaGsImageQword(ra_u64 lo, ra_u64 hi)
{
    RaGsImageBits(lo, hi, 128u);
}

static void RaGsImageHalf(ra_u64 value)
{
    RaGsImageBits(value, 0u, 64u);
}

static void RaGifData(ra_u64 lo, ra_u64 hi)
{
    if (g_ra_gif_pending == 0u)
    {
        u32 nloop = (u32)(lo & 0x7FFFu);
        u32 flg = (u32)((lo >> 58) & 3u);
        u32 nreg = (u32)((lo >> 60) & 0xFu);
        if (nreg == 0u) nreg = 16u;
        if (flg == 3u) flg = 2u;
        g_ra_gif_tag_eop = (u32)((lo >> 15) & 1u);
        g_ra_gif_eop = 0u;
        g_ra_gif_nreg = nreg;
        g_ra_gif_index = 0u;
        g_ra_gif_mode = flg;
        for (u32 i = 0; i < 16u; i++)
            g_ra_gif_reg[i] = (u32)((hi >> (i * 4u)) & 0xFu);
        if (lo & (1ull << 46)) RaGsWriteRegister(0u, (lo >> 47) & 0x7FFu);
        g_ra_gif_pending = flg == 2u ? nloop : nloop * nreg;
        if (g_ra_gif_pending == 0u)
        {
            g_ra_gif_eop = g_ra_gif_tag_eop;
            RaGsPresent(0);
        }
        return;
    }

    if (g_ra_gif_mode == 2u)
    {
        RaGsImageQword(lo, hi);
        g_ra_gif_pending--;
        if (g_ra_gif_pending == 0u)
        {
            g_ra_gif_eop = g_ra_gif_tag_eop;
            RaGsPresent(0);
        }
        return;
    }
    u32 reg = g_ra_gif_reg[g_ra_gif_index];
    if (g_ra_gif_mode == 0u)
    {
        if (reg == 0xEu) RaGsWriteRegister((u32)(hi & 0xFFu), lo);
        else RaGsWriteRegister(reg, lo);
        g_ra_gif_pending--;
        g_ra_gif_index = (g_ra_gif_index + 1u) % g_ra_gif_nreg;
    }
    else
    {
        RaGsWriteRegister(reg, lo);
        g_ra_gif_pending--;
        if (g_ra_gif_pending)
        {
            reg = g_ra_gif_reg[(g_ra_gif_index + 1u) % g_ra_gif_nreg];
            RaGsWriteRegister(reg, hi);
            g_ra_gif_pending--;
            g_ra_gif_index = (g_ra_gif_index + 2u) % g_ra_gif_nreg;
        }
        else g_ra_gif_index = (g_ra_gif_index + 1u) % g_ra_gif_nreg;
    }
    if (g_ra_gif_pending == 0u)
    {
        g_ra_gif_eop = g_ra_gif_tag_eop;
        RaGsPresent(0);
    }
}

static ra_u64 RaGsReadQword(u32 address, u32 half)
{
    u32 a = (address + half * 8u) & MEM_MASK;
    ra_u64 value = 0;
    for (u32 i = 0; i < 8u; i++)
        value |= (ra_u64)mem[(a + i) & MEM_MASK] << (i * 8u);
    return value;
}

static void RaGifTransfer(u32 address, u32 qwc)
{
    if (qwc > 0x100000u)
    {
        fprintf(stderr, "[GS] GIF transfer exceeds safety limit\n");
        return;
    }
    for (u32 i = 0; i < qwc; i++)
    {
        u32 a = (address + i * 16u) & MEM_MASK;
        RaGifData(RaGsReadQword(a, 0u), RaGsReadQword(a, 1u));
    }
}

static u32 RaVifRead32(const u8* data, u32 address)
{
    return (u32)data[address] | ((u32)data[address + 1u] << 8) |
           ((u32)data[address + 2u] << 16) | ((u32)data[address + 3u] << 24);
}

static void RaVu1WriteData(u32 address, u32 value)
{
    address &= 0x3FFCu;
    g_ra_vu1_data[address] = (u8)value;
    g_ra_vu1_data[address + 1u] = (u8)(value >> 8);
    g_ra_vu1_data[address + 2u] = (u8)(value >> 16);
    g_ra_vu1_data[address + 3u] = (u8)(value >> 24);
}

static u32 RaVu1ReadData(u32 address)
{
    address &= 0x3FFCu;
    return (u32)g_ra_vu1_data[address] | ((u32)g_ra_vu1_data[address + 1u] << 8) |
           ((u32)g_ra_vu1_data[address + 2u] << 16) |
           ((u32)g_ra_vu1_data[address + 3u] << 24);
}

static u32 RaVifReadBits(const u8* data, u32 bit_address, u32 width)
{
    u32 value = 0;
    for (u32 bit = 0; bit < width; bit++)
        value |= (u32)((data[(bit_address + bit) >> 3] >> ((bit_address + bit) & 7u)) & 1u) << bit;
    return value;
}

static u32 RaVifExtend(u32 value, u32 width, int unsigned_unpack)
{
    if (width >= 32u || unsigned_unpack || !(value & (1u << (width - 1u))))
        return value;
    return value | (~0u << width);
}

static int RaVif1Unpack(const u8* stream, u32 length, u32* position, u32 command,
                        u32 num, u32 immediate)
{
    u32 format = command & 0xFu;
    u32 components = format < 4u ? 1u : (format < 8u ? 2u : (format < 12u ? 3u : 4u));
    u32 bits = (format & 3u) == 0u ? 32u :
               (format & 3u) == 1u ? 16u :
               (format & 3u) == 2u ? 8u : 5u;
    if (format == 3u || format == 7u || format == 11u)
    {
        fprintf(stderr, "[VIF1] reserved UNPACK format %u\n", format);
        return 0;
    }

    if (num == 0u) num = 256u;
    u32 payload_bits = num * components * bits;
    u32 payload_bytes = (payload_bits + 7u) / 8u;
    u32 padded_bytes = (payload_bytes + 15u) & ~15u;
    if (*position > length || padded_bytes > length - *position)
    {
        fprintf(stderr, "[VIF1] truncated UNPACK payload (%u bytes required)\n", padded_bytes);
        return 0;
    }

    u32 start = immediate & 0x3FFu;
    if (immediate & 0x8000u) start += g_ra_vif1_tops;
    const u8* payload = stream + *position;
    u32 cycle_length = g_ra_vif1_cycle & 0xFFu;
    u32 write_length = (g_ra_vif1_cycle >> 8) & 0xFFu;
    if (cycle_length == 0u) cycle_length = 1u;
    if (write_length == 0u) write_length = 1u;
    int unsigned_unpack = (immediate & 0x4000u) != 0u;
    u32 mode = g_ra_vif1_mode & 3u;
    int masked = (command & 0x10u) != 0u;

    for (u32 vector = 0; vector < num; vector++)
    {
        u32 vector_data[4] = {0, 0, 0, 0};
        u32 input_base = vector * components * bits;
        if (components == 1u)
        {
            u32 scalar = RaVifExtend(RaVifReadBits(payload, input_base, bits), bits, unsigned_unpack);
            vector_data[0] = vector_data[1] = vector_data[2] = vector_data[3] = scalar;
        }
        else
            for (u32 lane = 0; lane < components; lane++)
                vector_data[lane] = RaVifExtend(
                    RaVifReadBits(payload, input_base + lane * bits, bits), bits, unsigned_unpack);

        u32 cycle_slot = vector / write_length;
        u32 dest = start + cycle_slot * cycle_length + vector % write_length;
        u32 mask_column = vector & 3u;
        for (u32 lane = 0; lane < 4u; lane++)
        {
            u32 value = vector_data[lane];
            u32 old_value = RaVu1ReadData(dest * 16u + lane * 4u);
            if (mode == 1u) value += old_value;
            else if (mode == 2u) value += g_ra_vif1_row[lane];

            if (masked)
            {
                u32 mask_shift = 2u * (mask_column * 4u + lane);
                u32 mask_mode = (g_ra_vif1_mask >> mask_shift) & 3u;
                if (mask_mode == 1u) continue;
                if (mask_mode == 2u) value = g_ra_vif1_row[lane];
                else if (mask_mode == 3u) value = g_ra_vif1_col[mask_column];
            }
            RaVu1WriteData(dest * 16u + lane * 4u, value);
        }
    }

    *position += padded_bytes;
    return 1;
}

static int RaVif1ParseStream(void)
{
    u32 position = 0u, length = g_ra_vif1_stream_len;
    while (position + 4u <= length)
    {
        u32 word = RaVifRead32(g_ra_vif1_stream, position);
        position += 4u;
        u32 command = (word >> 24) & 0x7Fu;
        u32 num = (word >> 16) & 0xFFu;
        u32 immediate = word & 0xFFFFu;

        switch (command)
        {
            case 0x00u:
                break;
            case 0x01u:
                g_ra_vif1_cycle = immediate;
                break;
            case 0x02u:
                g_ra_vif1_offset = immediate & 0x3FFu;
                g_ra_vif1_tops = g_ra_vif1_base;
                break;
            case 0x03u:
                g_ra_vif1_base = immediate & 0x3FFu;
                break;
            case 0x04u:
                break;
            case 0x05u:
                g_ra_vif1_mode = immediate & 3u;
                break;
            case 0x06u:
            case 0x07u:
            case 0x10u:
            case 0x11u:
            case 0x13u:
                break;
            case 0x14u:
                g_ra_vu1_tpc = (immediate & 0x3FFu) * 8u;
                if (!RaVu1Run(g_ra_vu1_tpc)) return 0;
                break;
            case 0x15u:
                g_ra_vu1_tpc = (immediate & 0x3FFu) * 8u;
                if (!RaVu1Run(g_ra_vu1_tpc)) return 0;
                break;
            case 0x17u:
                if (!RaVu1Run(g_ra_vu1_tpc)) return 0;
                break;
            case 0x20u:
                if (position + 4u > length) return 0;
                g_ra_vif1_mask = RaVifRead32(g_ra_vif1_stream, position);
                position += 4u;
                break;
            case 0x30u:
            case 0x31u:
                if (position + 16u > length)
                {
                    fprintf(stderr, "[VIF1] truncated STROW/STCOL payload\n");
                    return 0;
                }
                for (u32 i = 0; i < 4u; i++)
                {
                    u32 value = RaVifRead32(g_ra_vif1_stream, position);
                    if (command == 0x30u) g_ra_vif1_row[i] = value;
                    else g_ra_vif1_col[i] = value;
                    position += 4u;
                }
                break;
            case 0x4Au:
            {
                u32 byte_count = num ? num * 8u : 2048u;
                u32 padded = (byte_count + 15u) & ~15u;
                if (position > length || padded > length - position)
                {
                    fprintf(stderr, "[VIF1] truncated MPG microprogram payload\n");
                    return 0;
                }
                u32 destination = (immediate & 0x3FFu) * 8u;
                for (u32 i = 0; i < byte_count; i++)
                    g_ra_vu1_micro[(destination + i) & 0x3FFFu] = g_ra_vif1_stream[position + i];
                position += padded;
                break;
            }
            case 0x50u:
            case 0x51u:
            {
                u32 qwc = immediate ? immediate : 65536u;
                if (position & 15u) position = (position + 15u) & ~15u;
                if (position > length || qwc > (length - position) / 16u)
                {
                    fprintf(stderr, "[VIF1] truncated DIRECT payload (%u QWC required)\n", qwc);
                    return 0;
                }
                for (u32 i = 0; i < qwc; i++)
                {
                    const u8* qword = g_ra_vif1_stream + position + i * 16u;
                    RaGifData((ra_u64)RaVifRead32(qword, 0u) |
                                  ((ra_u64)RaVifRead32(qword, 4u) << 32),
                              (ra_u64)RaVifRead32(qword, 8u) |
                                  ((ra_u64)RaVifRead32(qword, 12u) << 32));
                }
                position += qwc * 16u;
                break;
            }
            default:
                if (command >= 0x60u && command <= 0x7Fu)
                {
                    if (!RaVif1Unpack(g_ra_vif1_stream, length, &position, command, num, immediate))
                        return 0;
                }
                else
                {
                    fprintf(stderr, "[VIF1] unsupported command 0x%02X at stream offset 0x%X\n",
                            command, position - 4u);
                    return 0;
                }
                break;
        }
    }
    return 1;
}

static int RaVif1AppendMemory(u32 address, u32 qwc)
{
    if (qwc > 0x100000u)
    {
        fprintf(stderr, "[VIF1] DMA transfer exceeds safety limit\n");
        return 0;
    }
    u32 byte_count = qwc * 16u;
    if (byte_count > RA_VIF1_STREAM_CAP - g_ra_vif1_stream_len)
    {
        fprintf(stderr, "[VIF1] command stream exceeds %u-byte buffer\n", RA_VIF1_STREAM_CAP);
        return 0;
    }
    u32 source = address & MEM_MASK;
    u32 first = MEM_SIZE - source;
    if (first > byte_count) first = byte_count;
    memcpy(g_ra_vif1_stream + g_ra_vif1_stream_len, mem + source, first);
    if (first < byte_count)
        memcpy(g_ra_vif1_stream + g_ra_vif1_stream_len + first, mem, byte_count - first);
    g_ra_vif1_stream_len += byte_count;
    return 1;
}

static void RaVif1DmaStart(void)
{
    u32 mode = (g_ra_dma_vif1[0] >> 2) & 3u;
    g_ra_vif1_stream_len = 0u;
    if (g_ra_dma_vif1[0] & 1u)
    {
        fprintf(stderr, "[VIF1] reverse-direction DMA is not implemented\n");
        g_ra_dma_vif1[0] &= ~0x100u;
        return;
    }
    if (mode == 0u)
    {
        if (RaVif1AppendMemory(g_ra_dma_vif1[1], g_ra_dma_vif1[2]))
        {
            g_ra_dma_vif1[1] = (g_ra_dma_vif1[1] + g_ra_dma_vif1[2] * 16u) & MEM_MASK;
            g_ra_dma_vif1[2] = 0u;
            RaVif1ParseStream();
        }
    }
    else if (mode == 1u)
    {
        u32 tadr = g_ra_dma_vif1[3] & MEM_MASK, call_stack[2], depth = 0u;
        int stream_valid = 1;
        for (u32 n = 0; n < 65536u; n++)
        {
            ra_u64 tag = RaGsReadQword(tadr, 0u);
            u32 id = (u32)((tag >> 28) & 7u);
            u32 qwc = (u32)(tag & 0xFFFFu);
            u32 address = (u32)((tag >> 32) & 0x7FFFFFFFu) & MEM_MASK;
            u32 next = (tadr + 16u) & MEM_MASK;
            if (g_ra_dma_vif1[0] & 0x40u)
            {
                if (!RaVif1AppendMemory(tadr, 1u)) { stream_valid = 0; break; }
            }
            if (id == 0u)
            {
                if (!RaVif1AppendMemory(address, qwc)) { stream_valid = 0; break; }
                tadr = next;
                break;
            }
            if (id == 1u)
            {
                if (!RaVif1AppendMemory(next, qwc)) { stream_valid = 0; break; }
                tadr = (next + qwc * 16u) & MEM_MASK;
            }
            else if (id == 2u)
            {
                if (!RaVif1AppendMemory(next, qwc)) { stream_valid = 0; break; }
                tadr = address;
            }
            else if (id == 3u || id == 4u)
            {
                if (!RaVif1AppendMemory(address, qwc)) { stream_valid = 0; break; }
                tadr = next;
            }
            else if (id == 5u && depth < 2u)
            {
                call_stack[depth++] = (next + qwc * 16u) & MEM_MASK;
                if (!RaVif1AppendMemory(next, qwc)) { stream_valid = 0; break; }
                tadr = address;
            }
            else if (id == 6u)
            {
                if (!RaVif1AppendMemory(next, qwc)) { stream_valid = 0; break; }
                if (!depth) { tadr = next; break; }
                tadr = call_stack[--depth];
            }
            else if (id == 7u)
            {
                if (!RaVif1AppendMemory(next, qwc)) { stream_valid = 0; break; }
                tadr = next;
                break;
            }
            else
            {
                fprintf(stderr, "[VIF1] invalid DMA chain tag %u\n", id);
                stream_valid = 0;
                break;
            }
        }
        g_ra_dma_vif1[3] = tadr;
        if (stream_valid) RaVif1ParseStream();
    }
    else
        fprintf(stderr, "[VIF1] DMA mode %u is not implemented\n", mode);
    g_ra_dma_vif1[0] &= ~0x100u;
}

static void RaDmaStart(void)
{
    u32 mode = (g_ra_dma_gif[0] >> 2) & 3u;
    if (mode == 0u)
    {
        RaGifTransfer(g_ra_dma_gif[1], g_ra_dma_gif[2]);
        g_ra_dma_gif[1] = (g_ra_dma_gif[1] + g_ra_dma_gif[2] * 16u) & MEM_MASK;
        g_ra_dma_gif[2] = 0u;
    }
    else if (mode == 1u)
    {
        u32 tadr = g_ra_dma_gif[3] & MEM_MASK, call_stack[2], depth = 0;
        for (u32 n = 0; n < 65536u; n++)
        {
            ra_u64 tag = RaGsReadQword(tadr, 0u);
            u32 id = (u32)((tag >> 28) & 7u);
            u32 qwc = (u32)(tag & 0xFFFFu);
            u32 addr = (u32)((tag >> 32) & 0x7FFFFFFFu) & MEM_MASK;
            u32 next = (tadr + 16u) & MEM_MASK;
            if (g_ra_dma_gif[0] & 0x40u)
                RaGifData(tag, RaGsReadQword(tadr, 1u));
            if (id == 0u) { RaGifTransfer(addr, qwc); break; }
            else if (id == 1u) { RaGifTransfer(next, qwc); tadr = (next + qwc * 16u) & MEM_MASK; }
            else if (id == 2u) { RaGifTransfer(next, qwc); tadr = addr; }
            else if (id == 3u || id == 4u) { RaGifTransfer(addr, qwc); tadr = next; }
            else if (id == 5u && depth < 2u)
            {
                call_stack[depth++] = (next + qwc * 16u) & MEM_MASK;
                RaGifTransfer(next, qwc);
                tadr = addr;
            }
            else if (id == 6u && depth) { RaGifTransfer(next, qwc); tadr = call_stack[--depth]; }
            else if (id == 7u) { RaGifTransfer(next, qwc); break; }
            else { fprintf(stderr, "[GS] invalid GIF DMA chain tag %u\n", id); break; }
        }
        g_ra_dma_gif[3] = tadr;
    }
    else
        fprintf(stderr, "[GS] GIF DMA mode %u is not implemented yet\n", mode);
    g_ra_dma_gif[0] &= ~0x100u;
}

static int RaDmaRead(u32 addr, u32* value)
{
    if ((addr < 0x10009000u || addr > 0x10009030u) &&
        (addr < 0x1000A000u || addr > 0x1000A030u))
        return 0;
    if ((addr & 0xFu) != 0u) return 0;
    if (addr < 0x1000A000u)
        *value = g_ra_dma_vif1[(addr - 0x10009000u) >> 4];
    else
        *value = g_ra_dma_gif[(addr - 0x1000A000u) >> 4];
    return 1;
}

static int RaDmaWrite(u32 addr, u32 value)
{
    if ((addr < 0x10009000u || addr > 0x10009030u) &&
        (addr < 0x1000A000u || addr > 0x1000A030u))
        return 0;
    if ((addr & 0xFu) != 0u) return 0;
    if (addr < 0x1000A000u)
    {
        u32 index = (addr - 0x10009000u) >> 4;
        g_ra_dma_vif1[index] = value;
        if (index == 0u && (value & 0x100u)) RaVif1DmaStart();
    }
    else
    {
        u32 index = (addr - 0x1000A000u) >> 4;
        g_ra_dma_gif[index] = value;
        if (index == 0u && (value & 0x100u)) RaDmaStart();
    }
    return 1;
}

#include "PS2Vu1Runtime.h"

#endif
