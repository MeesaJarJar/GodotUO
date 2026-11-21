// SPDX-License-Identifier: BSD-2-Clause
// PORT DEVIATION (GUO): SuperRes 4x hue-safety (the gray-base invariant).

using System;

namespace GUO.Renderer.SuperRes
{
    internal static class SrGray
    {
        public const int SpreadTolerance = 4;

        public static bool IsOpaqueGray(uint p)
        {
            if ((p >> 24) == 0)
            {
                return false;
            }

            byte r = (byte)p;
            return r == (byte)(p >> 8) && r == (byte)(p >> 16);
        }

        public static void RestoreGrayBlocks(byte[] srRgb, uint[] native, int natW, int natH, int srW, int srH)
        {
            if (srRgb == null || native == null)
            {
                return;
            }

            if (natW <= 0 || natH <= 0 || srW <= 0 || srH <= 0)
            {
                return;
            }

            if (native.Length < natW * natH || srRgb.Length < srW * srH * 3)
            {
                return;
            }

            for (int y = 0; y < srH; y++)
            {
                int sy = (y * natH) / srH;
                int nrow = sy * natW;
                int srow = y * srW;
                for (int x = 0; x < srW; x++)
                {
                    uint p = native[nrow + ((x * natW) / srW)];
                    if (!IsOpaqueGray(p))
                    {
                        continue;
                    }

                    int si = (srow + x) * 3;
                    int gray = (srRgb[si] + srRgb[si + 1] + srRgb[si + 2]) / 3;
                    byte g = (byte)gray;
                    srRgb[si] = g;
                    srRgb[si + 1] = g;
                    srRgb[si + 2] = g;
                }
            }
        }

        public static bool IsSrGraySafe(byte[] srRgba, int srW, int srH, uint[] native, int natW, int natH, int spreadTol = SpreadTolerance)
        {
            if (srRgba == null || native == null)
            {
                return false;
            }

            if (natW <= 0 || natH <= 0 || srW <= 0 || srH <= 0)
            {
                return false;
            }

            if (native.Length < natW * natH || srRgba.Length < srW * srH * 4)
            {
                return false;
            }

            int step = (srW * srH > 1024 * 1024) ? 2 : 1;
            for (int y = 0; y < srH; y += step)
            {
                int sy = (y * natH) / srH;
                int nrow = sy * natW;
                int srow = y * srW;
                for (int x = 0; x < srW; x += step)
                {
                    uint p = native[nrow + ((x * natW) / srW)];
                    if (!IsOpaqueGray(p))
                    {
                        continue;
                    }

                    int si = (srow + x) * 4;
                    if (srRgba[si + 3] == 0)
                    {
                        continue;
                    }

                    int r = srRgba[si];
                    int g = srRgba[si + 1];
                    int b = srRgba[si + 2];
                    int mx = Math.Max(r, Math.Max(g, b));
                    int mn = Math.Min(r, Math.Min(g, b));
                    if (mx - mn > spreadTol)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
