#ifndef RA_PS2_VU1_RUNTIME_H
#define RA_PS2_VU1_RUNTIME_H

/*
 * Bounded VU1 interpreter. Instruction encodings follow the PS2 VU
 * Instruction Manual; GIF packet framing follows https://psi-rockin.github.io/ps2tek/
 */

#define RA_VU1_MICRO_BYTES 16384u
#define RA_VU1_DATA_BYTES 16384u
#define RA_VU1_MAX_CYCLES 100000u
#define RA_VU1_MAX_DATA_ACCESSES 16384u
#define RA_VU1_MAX_XGKICK_QWORDS 1024u

static u32 RaVu1Read32(const u8* memory, u32 address)
{
    return (u32)memory[address] |
           ((u32)memory[address + 1u] << 8) |
           ((u32)memory[address + 2u] << 16) |
           ((u32)memory[address + 3u] << 24);
}

static float RaVu1Float(u32 bits)
{
    union { u32 u; float f; } value;
    value.u = bits;
    return value.f;
}

static u32 RaVu1FloatBits(float value)
{
    union { u32 u; float f; } bits;
    bits.f = value;
    return bits.u;
}

static int32_t RaVu1Sign11(u32 value)
{
    value &= 0x7FFu;
    return (value & 0x400u) ? (int32_t)value - 0x800 : (int32_t)value;
}

static void RaVu1SetVf(float vf[32][4], u32 reg, u32 lane, float value)
{
    if (reg != 0u)
        vf[reg & 31u][lane & 3u] = value;
}

static void RaVu1SetVi(u32 vi[16], u32 reg, u32 value)
{
    if ((reg & 15u) != 0u)
        vi[reg & 15u] = value & 0xFFFFu;
}

static int RaVu1UnsupportedLower(u32 instruction, u32 pc)
{
    fprintf(stderr, "[VU1] unsupported lower instruction 0x%08x at 0x%04x\n",
            instruction, pc);
    return 0;
}

static void RaVu1TransferVector(float vf[32][4], u32 reg, u32 qword,
                               u32 mask, int store)
{
    u32 address = (qword & 0x3FFu) * 16u;
    for (u32 lane = 0u; lane < 4u; lane++)
    {
        if ((mask & (1u << lane)) == 0u)
            continue;
        if (!store)
            RaVu1SetVf(vf, reg, lane,
                       RaVu1Float(RaVu1Read32(g_ra_vu1_data, address + lane * 4u)));
        else
        {
            u32 value = RaVu1FloatBits(vf[reg & 31u][lane]);
            g_ra_vu1_data[address + lane * 4u] = (u8)value;
            g_ra_vu1_data[address + lane * 4u + 1u] = (u8)(value >> 8);
            g_ra_vu1_data[address + lane * 4u + 2u] = (u8)(value >> 16);
            g_ra_vu1_data[address + lane * 4u + 3u] = (u8)(value >> 24);
        }
    }
}

static int RaVu1Xgkick(u32 address)
{
    u32 sent = 0u;
    address &= 0x3FFu;
    while (sent < RA_VU1_MAX_XGKICK_QWORDS)
    {
        u32 byte_address = (address * 16u) & (RA_VU1_DATA_BYTES - 1u);
        ra_u64 lo = (ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address) |
                    ((ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 4u) << 32);
        ra_u64 hi = (ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 8u) |
                    ((ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 12u) << 32);
        u32 loops, nreg, format, payload_qwords;
        int eop;

        if (sent == 0u && lo == 0u && hi == 0u)
        {
            fprintf(stderr, "[VU1] XGKICK at empty GIF tag\n");
            return 0;
        }

        loops = (u32)(lo & 0x7FFFu);
        eop = (int)((lo >> 15) & 1u);
        format = (u32)((lo >> 58) & 3u);
        nreg = (u32)((lo >> 60) & 15u);
        if (nreg == 0u) nreg = 16u;
        if (format == 2u || format == 3u)
            payload_qwords = loops;
        else if (format == 1u)
            payload_qwords = (loops * nreg + 1u) / 2u;
        else
            payload_qwords = loops * nreg;

        if (payload_qwords + sent + 1u > RA_VU1_MAX_XGKICK_QWORDS)
        {
            fprintf(stderr, "[VU1] XGKICK packet exceeds %u-qword limit\n",
                    RA_VU1_MAX_XGKICK_QWORDS);
            return 0;
        }

        RaGifData(lo, hi);
        address = (address + 1u) & 0x3FFu;
        sent++;
        for (u32 i = 0u; i < payload_qwords; i++)
        {
            byte_address = (address * 16u) & (RA_VU1_DATA_BYTES - 1u);
            lo = (ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address) |
                 ((ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 4u) << 32);
            hi = (ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 8u) |
                 ((ra_u64)RaVu1Read32(g_ra_vu1_data, byte_address + 12u) << 32);
            RaGifData(lo, hi);
            address = (address + 1u) & 0x3FFu;
            sent++;
        }
        if (eop)
            return 1;
    }

    fprintf(stderr, "[VU1] XGKICK did not reach GIF EOP within transfer limit\n");
    return 0;
}

static int RaVu1Run(u32 start)
{
    static float vf[32][4];
    static float acc[4];
    static u32 vi[16];
    static u32 ireg;
    u32 pc = start;
    u32 pending_target = 0u, pending_branch = 0u;
    u32 pending_end = 0u;
    u32 data_accesses = 0u;

    if ((start & 7u) != 0u || start >= RA_VU1_MICRO_BYTES)
    {
        fprintf(stderr, "[VU1] invalid micro-PC start: 0x%08x\n", start);
        return 0;
    }
    vf[0][0] = vf[0][1] = vf[0][2] = 0.0f;
    vf[0][3] = 1.0f;
    vi[0] = 0u;
    (void)ireg;
    for (u32 cycle = 0u; cycle < RA_VU1_MAX_CYCLES; cycle++)
    {
        u32 lower, upper, upper_op, fd, fs, ft, mask, upper_code;
        u32 next_pc, branch_now = 0u, branch_target = 0u;
        u32 end_now;
        float scalar;

        if (pc > RA_VU1_MICRO_BYTES - 8u)
        {
            fprintf(stderr, "[VU1] micro-PC out of range: 0x%04x\n", pc);
            return 0;
        }
        lower = RaVu1Read32(g_ra_vu1_micro, pc);
        upper = RaVu1Read32(g_ra_vu1_micro, pc + 4u);
        next_pc = pc + 8u;
        end_now = (upper >> 30) & 1u;

        if ((upper & 0x18000000u) != 0u)
        {
            fprintf(stderr, "[VU1] debug-break/halt upper instruction at 0x%04x\n", pc);
            return 0;
        }
        if ((upper & 0x06000000u) != 0u)
        {
            fprintf(stderr, "[VU1] reserved upper encoding at 0x%04x\n", pc);
            return 0;
        }

        upper_code = upper & 0x7FFu;
        upper_op = upper & 0x3Fu;
        fd = (upper >> 6) & 31u;
        fs = (upper >> 11) & 31u;
        ft = (upper >> 16) & 31u;
        mask = ((upper >> 24) & 1u) |
               (((upper >> 23) & 1u) << 1) |
               (((upper >> 22) & 1u) << 2) |
               (((upper >> 21) & 1u) << 3);

        if (upper_code == 0x2FFu)
        {
        }
        else if (upper_op <= 0x1Bu ||
                 (upper_op >= 0x28u && upper_op <= 0x2Eu))
        {
            u32 broadcast = upper_op <= 0x1Bu;
            u32 family = broadcast ? upper_op >> 2 :
                         upper_op == 0x28u ? 0u :
                         upper_op == 0x29u ? 2u :
                         upper_op == 0x2Au ? 1u :
                         upper_op == 0x2Bu ? 3u :
                         upper_op - 0x28u;
            u32 component = upper_op & 3u;
            scalar = (ft == 0u && component == 3u) ? 1.0f :
                     (ft == 0u ? 0.0f : vf[ft][component]);
            for (u32 lane = 0u; lane < 4u; lane++)
            {
                float a, b, result, product;
                if ((mask & (1u << lane)) == 0u || fd == 0u)
                    continue;
                a = fs == 0u ? (lane == 3u ? 1.0f : 0.0f) : vf[fs][lane];
                b = broadcast ? scalar :
                    (ft == 0u ? (lane == 3u ? 1.0f : 0.0f) : vf[ft][lane]);
                product = a * b;
                if (family == 0u) result = a + b;
                else if (family == 1u) result = a - b;
                else if (family == 2u) result = acc[lane] + product;
                else if (family == 3u) result = acc[lane] - product;
                else if (family == 4u) result = a > b ? a : b;
                else if (family == 5u) result = a < b ? a : b;
                else result = product;
                RaVu1SetVf(vf, fd, lane, result);
            }
        }
        else if (upper_code == 0x2BCu || upper_code == 0x2BDu ||
                 upper_code == 0x2FCu || upper_code == 0x2FDu)
        {
            u32 family = upper_code == 0x2BCu ? 0u :
                         upper_code == 0x2BDu ? 1u :
                         upper_code == 0x2FCu ? 2u : 3u;
            for (u32 lane = 0u; lane < 4u; lane++)
            {
                float a, b;
                if ((mask & (1u << lane)) == 0u)
                    continue;
                a = fs == 0u ? (lane == 3u ? 1.0f : 0.0f) : vf[fs][lane];
                b = ft == 0u ? (lane == 3u ? 1.0f : 0.0f) : vf[ft][lane];
                if (family == 0u) acc[lane] = a + b;
                else if (family == 1u) acc[lane] += a * b;
                else if (family == 2u) acc[lane] = a - b;
                else acc[lane] -= a * b;
            }
        }
        else
        {
            fprintf(stderr, "[VU1] unsupported upper opcode 0x%02x at 0x%04x\n",
                    upper_op, pc);
            return 0;
        }

        if ((upper >> 31) & 1u)
        {
            ireg = lower;
        }
        else
        {
            u32 op = lower >> 25;
            u32 rt = (lower >> 16) & 31u;
            u32 rs = (lower >> 11) & 31u;
            u32 rd = (lower >> 6) & 31u;
            u32 fn = lower & 63u;
            u32 immediate = lower & 0x7FFu;
            u32 dest_mask = ((lower >> 24) & 1u) |
                            (((lower >> 23) & 1u) << 1) |
                            (((lower >> 22) & 1u) << 2) |
                            (((lower >> 21) & 1u) << 3);

            if (op == 0u || op == 1u || op == 4u || op == 5u)
            {
                u32 vf_index = rt & 31u;
                u32 vi_index = rs & 15u;
                u32 qword = (vi[vi_index] + immediate) & 0x3FFu;
                if (++data_accesses > RA_VU1_MAX_DATA_ACCESSES)
                {
                    fprintf(stderr, "[VU1] data-memory access limit exceeded\n");
                    return 0;
                }
                RaVu1TransferVector(vf, vf_index, qword, dest_mask,
                                    op == 1u || op == 5u);
            }
            else if (op == 8u || op == 9u)
            {
                /* The manual lists class 0x09 as ISUBIU. */
                u32 imm12 = (((lower >> 21) & 15u) << 11) | immediate;
                if (op == 8u)
                    RaVu1SetVi(vi, rt, vi[rs & 15u] + imm12);
                else
                    RaVu1SetVi(vi, rt, vi[rs & 15u] - imm12);
            }
            else if (op == 0x20u || op == 0x21u ||
                     op == 0x28u || op == 0x29u ||
                     op == 0x2Du || op == 0x2Eu || op == 0x2Fu)
            {
                if (((lower >> 21) & 15u) != 0u ||
                    (op == 0x20u && (rt != 0u || rs != 0u)) ||
                    (op == 0x21u && rs != 0u) ||
                    ((op == 0x2Du || op == 0x2Eu || op == 0x2Fu) && rt != 0u))
                {
                    fprintf(stderr, "[VU1] reserved branch encoding at 0x%04x\n", pc);
                    return 0;
                }
                if (pending_branch)
                {
                    fprintf(stderr, "[VU1] branch in branch delay slot at 0x%04x\n", pc);
                    return 0;
                }
                int take = 1;
                int32_t signed_rs = (int16_t)vi[rs & 15u];
                if (op == 0x28u)
                    take = vi[rs & 15u] == vi[rt & 15u];
                else if (op == 0x29u)
                    take = vi[rs & 15u] != vi[rt & 15u];
                else if (op == 0x2Du)
                    take = signed_rs > 0;
                else if (op == 0x2Eu)
                    take = signed_rs <= 0;
                else if (op == 0x2Fu)
                    take = signed_rs >= 0;
                if (op == 0x21u)
                    RaVu1SetVi(vi, rt, pc + 16u);
                branch_now = 1u;
                if (take)
                {
                    branch_target = (u32)((int32_t)next_pc +
                        RaVu1Sign11(immediate) * 8);
                }
                else
                    branch_target = pc + 16u;
            }
            else if (op == 0x40u)
            {
                if (fn == 0x30u)
                {
                    if (dest_mask != 0u) return RaVu1UnsupportedLower(lower, pc);
                    RaVu1SetVi(vi, rt, vi[rs & 15u] + vi[rd & 15u]);
                }
                else if (fn == 0x31u)
                {
                    if (dest_mask != 0u) return RaVu1UnsupportedLower(lower, pc);
                    RaVu1SetVi(vi, rt, vi[rs & 15u] - vi[rd & 15u]);
                }
                else if (fn == 0x32u)
                {
                    if (dest_mask != 0u) return RaVu1UnsupportedLower(lower, pc);
                    u32 imm5 = (lower >> 6) & 31u;
                    int32_t signed_imm5 = (imm5 & 16u) ?
                        (int32_t)imm5 - 32 : (int32_t)imm5;
                    RaVu1SetVi(vi, rt, vi[rs & 15u] + (u32)signed_imm5);
                }
                else if (fn == 0x33u)
                {
                    if (dest_mask != 0u) return RaVu1UnsupportedLower(lower, pc);
                    RaVu1SetVi(vi, rt, vi[rs & 15u] | vi[rd & 15u]);
                }
                else if (fn == 0x34u)
                {
                    if (dest_mask != 0u) return RaVu1UnsupportedLower(lower, pc);
                    RaVu1SetVi(vi, rt, vi[rs & 15u] & vi[rd & 15u]);
                }
                else if ((fn == 0x3Cu || fn == 0x3Du ||
                          fn == 0x3Eu || fn == 0x3Fu) && rd == 0x0Du)
                {
                    u32 load = fn == 0x3Cu || fn == 0x3Eu;
                    u32 predecrement = fn == 0x3Eu || fn == 0x3Fu;
                    u32 postincrement = fn == 0x3Cu || fn == 0x3Du;
                    u32 base_reg = load ? rs & 15u : rt & 15u;
                    u32 vf_reg = load ? rt & 31u : rs & 31u;
                    if (predecrement)
                        RaVu1SetVi(vi, base_reg, vi[base_reg] - 8u);
                    if (++data_accesses > RA_VU1_MAX_DATA_ACCESSES)
                    {
                        fprintf(stderr, "[VU1] data-memory access limit exceeded\n");
                        return 0;
                    }
                    RaVu1TransferVector(vf, vf_reg, vi[base_reg], dest_mask, !load);
                    if (postincrement)
                        RaVu1SetVi(vi, base_reg, vi[base_reg] + 8u);
                }
                else if (fn == 0x3Cu && rd == 0x1Bu &&
                         dest_mask == 0u && rt == 0u)
                {
                    if (!RaVu1Xgkick(vi[rs & 15u]))
                        return 0;
                }
                else
                    return RaVu1UnsupportedLower(lower, pc);
            }
            else
                return RaVu1UnsupportedLower(lower, pc);
        }

        if (pending_end)
            return 1;
        if (pending_branch)
            next_pc = pending_target;
        pending_branch = branch_now;
        pending_target = branch_target;
        pending_end = end_now;
        pc = next_pc;
    }

    fprintf(stderr, "[VU1] cycle limit (%u) exceeded\n", RA_VU1_MAX_CYCLES);
    return 0;
}

#if defined(RA_VU1_RUNTIME_SELF_TEST)
static void RaVu1TestPut32(u8* memory, u32 address, u32 value)
{
    memory[address] = (u8)value;
    memory[address + 1u] = (u8)(value >> 8);
    memory[address + 2u] = (u8)(value >> 16);
    memory[address + 3u] = (u8)(value >> 24);
}

static void RaVu1TestPutInstruction(u32 pc, u32 lower, u32 upper)
{
    RaVu1TestPut32(g_ra_vu1_micro, pc, lower);
    RaVu1TestPut32(g_ra_vu1_micro, pc + 4u, upper);
}

static u32 RaVu1TestMemoryWord(u32 qword, u32 lane)
{
    return RaVu1Read32(g_ra_vu1_data, qword * 16u + lane * 4u);
}

static u32 RaVu1TestSq(u32 vf_index, u32 qword)
{
    return (1u << 25) | (0xFu << 21) | (vf_index << 16) | qword;
}

static int RaVu1RuntimeSelfTest(void)
{
    const u32 nop = 0x2FFu;
    const u32 eop_nop = 0x40000000u | nop;
    const u32 all_lanes = 0xFu << 21;
    const u32 vf1_load = all_lanes | (1u << 16) | 1u;
    const u32 vf1_store_q2 = (1u << 25) | all_lanes | (1u << 16) | 2u;
    u32 partial_lanes = (1u << 24) | (1u << 22);
    u32 partial_load = partial_lanes | (1u << 16) | 1u;

    RaVu1TestPut32(g_ra_vu1_data, 16u, 0x3F800000u);
    RaVu1TestPut32(g_ra_vu1_data, 20u, 0x40000000u);
    RaVu1TestPut32(g_ra_vu1_data, 24u, 0x40400000u);
    RaVu1TestPut32(g_ra_vu1_data, 28u, 0x40800000u);
    RaVu1TestPut32(g_ra_vu1_data, 32u, 0u);
    RaVu1TestPut32(g_ra_vu1_data, 36u, 0u);
    RaVu1TestPut32(g_ra_vu1_data, 40u, 0u);
    RaVu1TestPut32(g_ra_vu1_data, 44u, 0u);
    RaVu1TestPutInstruction(0u, partial_load, nop);
    RaVu1TestPutInstruction(8u, vf1_store_q2, eop_nop);
    RaVu1TestPutInstruction(16u, 0u, nop);
    if (!RaVu1Run(0u) ||
        RaVu1TestMemoryWord(2u, 0u) != 0x3F800000u ||
        RaVu1TestMemoryWord(2u, 1u) != 0u ||
        RaVu1TestMemoryWord(2u, 2u) != 0x40400000u ||
        RaVu1TestMemoryWord(2u, 3u) != 0u)
        return 0;

    for (u32 lane = 0u; lane < 4u; lane++)
    {
        RaVu1TestPut32(g_ra_vu1_data, 48u + lane * 4u, 0u);
        RaVu1TestPut32(g_ra_vu1_data, 64u + lane * 4u, 0u);
        RaVu1TestPut32(g_ra_vu1_data, 80u + lane * 4u, 0u);
    }
    RaVu1TestPutInstruction(0u, (0x20u << 25) | 2u, nop);
    RaVu1TestPutInstruction(8u, RaVu1TestSq(1u, 3u), nop);
    RaVu1TestPutInstruction(16u, RaVu1TestSq(1u, 5u), nop);
    RaVu1TestPutInstruction(24u, RaVu1TestSq(1u, 4u), eop_nop);
    RaVu1TestPutInstruction(32u, 0u, nop);
    if (!RaVu1Run(0u) ||
        RaVu1TestMemoryWord(3u, 0u) != 0x3F800000u ||
        RaVu1TestMemoryWord(3u, 2u) != 0x40400000u ||
        RaVu1TestMemoryWord(4u, 0u) != 0x3F800000u ||
        RaVu1TestMemoryWord(5u, 0u) != 0u)
        return 0;

    RaVu1TestPut32(g_ra_vu1_data, 16u, 0x3F800000u);
    RaVu1TestPut32(g_ra_vu1_data, 20u, 0x40000000u);
    RaVu1TestPut32(g_ra_vu1_data, 24u, 0x40400000u);
    RaVu1TestPut32(g_ra_vu1_data, 28u, 0x40800000u);
    RaVu1TestPut32(g_ra_vu1_data, 96u, 0x41200000u);
    RaVu1TestPut32(g_ra_vu1_data, 100u, 0x41A00000u);
    RaVu1TestPut32(g_ra_vu1_data, 104u, 0x41F00000u);
    RaVu1TestPut32(g_ra_vu1_data, 108u, 0x42200000u);
    for (u32 lane = 0u; lane < 4u; lane++)
        RaVu1TestPut32(g_ra_vu1_data, 112u + lane * 4u, 0u);
    RaVu1TestPutInstruction(0u, vf1_load, nop);
    RaVu1TestPutInstruction(8u, all_lanes | (2u << 16) | 6u, nop);
    RaVu1TestPutInstruction(16u, 0u,
        partial_lanes | (3u << 6) | (1u << 11) | (2u << 16) | 0x28u);
    RaVu1TestPutInstruction(24u, RaVu1TestSq(3u, 7u), eop_nop);
    RaVu1TestPutInstruction(32u, 0u, nop);
    if (!RaVu1Run(0u) ||
        RaVu1TestMemoryWord(7u, 0u) != 0x41300000u ||
        RaVu1TestMemoryWord(7u, 1u) != 0u ||
        RaVu1TestMemoryWord(7u, 2u) != 0x42040000u ||
        RaVu1TestMemoryWord(7u, 3u) != 0u)
        return 0;

    RaVu1TestPutInstruction(0u, vf1_load, nop);
    RaVu1TestPutInstruction(8u, all_lanes | (2u << 16) | 6u, nop);
    RaVu1TestPutInstruction(16u, 0u,
        (0xFu << 21) | (2u << 16) | (1u << 11) | 0x2BCu);
    RaVu1TestPutInstruction(24u, 0u,
        all_lanes | (3u << 6) | (1u << 11) | (2u << 16) | 0x29u);
    RaVu1TestPutInstruction(32u, RaVu1TestSq(3u, 8u), eop_nop);
    RaVu1TestPutInstruction(40u, 0u, nop);
    if (!RaVu1Run(0u) ||
        RaVu1TestMemoryWord(8u, 0u) != 0x41A80000u ||
        RaVu1TestMemoryWord(8u, 1u) != 0x42780000u ||
        RaVu1TestMemoryWord(8u, 2u) != 0x42F60000u ||
        RaVu1TestMemoryWord(8u, 3u) != 0x434C0000u)
        return 0;

    for (u32 lane = 0u; lane < 4u; lane++)
        RaVu1TestPut32(g_ra_vu1_data, 144u + lane * 4u, 0u);
    RaVu1TestPutInstruction(0u, (8u << 25) | (1u << 16) | 1u, nop);
    RaVu1TestPutInstruction(8u, (0x40u << 25) | all_lanes |
        (4u << 16) | (1u << 11) | (13u << 6) | 0x3Cu, nop);
    RaVu1TestPutInstruction(16u, (0x40u << 25) | all_lanes |
        (1u << 16) | (4u << 11) | (13u << 6) | 0x3Du, eop_nop);
    RaVu1TestPutInstruction(24u, 0u, nop);
    if (!RaVu1Run(0u) ||
        RaVu1TestMemoryWord(9u, 0u) != 0x3F800000u ||
        RaVu1TestMemoryWord(9u, 1u) != 0x40000000u ||
        RaVu1TestMemoryWord(9u, 2u) != 0x40400000u ||
        RaVu1TestMemoryWord(9u, 3u) != 0x40800000u)
        return 0;
    return 1;
}
#endif

#endif
