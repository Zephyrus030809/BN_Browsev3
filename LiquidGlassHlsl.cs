namespace LocalMediaBrowser
{
    /// <summary>Mã nguồn HLSL nhúng sẵn (cùng nội dung với LiquidGlass.hlsl) để không phải sửa csproj.</summary>
    internal static class LiquidGlassHlsl
    {
        public const string Source = """
            // LiquidGlass.hlsl  —  WPF ShaderEffect, Shader Model 3.0
            // Đầu vào duy nhất: ảnh nền (VisualBrush của trang web đang chạy) đã được căn đúng vùng phía sau kính.
            // QUALITY = 1 : 3 kênh màu (tán sắc), 12 mẫu/ kênh        QUALITY = 0 : 1 kênh, 8 mẫu (chế độ nhẹ)

            #ifndef QUALITY
            #define QUALITY 1
            #endif

            #if QUALITY >= 1
              #define TAPS 12
            #else
              #define TAPS 8
            #endif

            sampler2D Input : register(s0);

            float4 Geo       : register(c0);   // nửa rộng, nửa cao của hình kính (px), bán kính góc, lề đệm (px)
            float4 Size      : register(c1);   // rộng, cao của vùng vẽ (gồm lề), độ rộng mép vát (bezel), số mũ squircle
            float4 Opt       : register(c2);   // độ khúc xạ (px), tán sắc, bán kính blur (px), độ bão hòa
            float4 TintDark  : register(c3);   // rgb + alpha khi kính ở chế độ tối
            float4 TintLight : register(c4);   // rgb + alpha khi kính ở chế độ sáng
            float4 Light     : register(c5);   // vị trí điểm sáng (px, theo vùng vẽ), cường độ, góc nguồn sáng (rad)
            float4 Adapt     : register(c6);   // chế độ 0=tối..1=sáng, cường độ viền, hạt giống dither, scrim (Clear)
            float4 BaseCol   : register(c7);   // màu nền dự phòng (rgb), độ dày cảm nhận (a)

            float hash12(float2 p)
            {
                float3 p3 = frac(float3(p.x, p.y, p.x) * 0.1031);
                p3 += dot(p3, p3.yzx + 33.33);
                return frac((p3.x + p3.y) * p3.z);
            }

            // Hộp bo góc liên tục: góc là siêu-elip (|x|^n + |y|^n)^(1/n) thay vì cung tròn
            float sdSquircleBox(float2 p, float2 b, float r, float n)
            {
                float2 q  = abs(p) - b + r;
                float2 qp = max(q, 0.0) + 1e-4;
                float2 qn = pow(qp, n);
                float corner = pow(qn.x + qn.y, 1.0 / n);
                return min(max(q.x, q.y), 0.0) + corner - r;
            }

            // Lấy mẫu nền ở tọa độ điểm ảnh của vùng vẽ; phần trong suốt được trộn với màu nền dự phòng
            float3 fetch(float2 pos, float2 lensSize)
            {
                float2 uv = saturate(pos / lensSize);
                float4 c = tex2Dlod(Input, float4(uv.x, uv.y, 0.0, 0.0));
                return c.rgb + BaseCol.rgb * (1.0 - c.a);
            }

            // Blur đĩa Vogel, bán kính thay đổi theo điểm ảnh, xoay ngẫu nhiên để không lộ họa tiết
            float3 blurAt(float2 centerPx, float2 lensSize, float radiusPx, float rot)
            {
                float3 acc = fetch(centerPx, lensSize);
                float wsum = 1.0;

                [unroll]
                for (int i = 0; i < TAPS; i++)
                {
                    float a  = (float)i * 2.39996323 + rot;
                    float rr = sqrt(((float)i + 0.5) / (float)TAPS) * radiusPx;
                    float2 off = float2(cos(a), sin(a)) * rr;
                    float w = 1.0 - 0.55 * (rr / max(radiusPx, 0.001));
                    acc  += fetch(centerPx + off, lensSize) * w;
                    wsum += w;
                }
                return acc / wsum;
            }

            float4 main(float2 uv : TEXCOORD0) : COLOR0
            {
                float2 lensSize = Size.xy;
                float2 px = uv * lensSize;
                float2 p  = px - lensSize * 0.5;

                float2 b = Geo.xy;
                float  r = min(Geo.z, min(b.x, b.y));
                float  n = Size.w;

                float sd    = sdSquircleBox(p, b, r, n);
                float cover = saturate(0.5 - sd);               // khử răng cưa 1px
                if (cover <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);

                // Pháp tuyến hướng ra ngoài (sai phân hữu hạn của SDF)
                float2 g = float2(
                    sdSquircleBox(p + float2(1.0, 0.0), b, r, n) - sdSquircleBox(p - float2(1.0, 0.0), b, r, n),
                    sdSquircleBox(p + float2(0.0, 1.0), b, r, n) - sdSquircleBox(p - float2(0.0, 1.0), b, r, n));
                float2 nrm = normalize(g + 1e-5);

                // Thấu kính lồi: t = 0 ở mép, 1 ở cuối vùng vát. Độ dốc mặt cong quyết định độ lệch tia.
                float thick = BaseCol.a;
                float depth = max(-sd, 0.0);
                float bezel = max(Size.z, 1.0);
                float t     = saturate(depth / bezel);
                float u     = 1.0 - t;                           // 1 ở mép -> 0 ở trong
                float root  = sqrt(max(1.0 - u * u, 0.0));
                float slope = min(u / max(root, 0.2), 3.0);

                float mag = slope * Opt.x * thick;               // px
                float2 dir = -nrm;                               // kéo nội dung từ trong ra phía mép (phóng đại)

                float rot = hash12(px) * 6.2831853;
                float blurPx = Opt.z * (1.0 - 0.7 * u);          // mép trong suốt hơn, giữa mờ hơn

            #if QUALITY >= 1
                float k = Opt.y;                                 // tán sắc: mỗi kênh lệch một tỉ lệ
                float cr = blurAt(px + dir * mag * (1.0 - k), lensSize, blurPx, rot).r;
                float cg = blurAt(px + dir * mag,             lensSize, blurPx, rot).g;
                float cb = blurAt(px + dir * mag * (1.0 + k), lensSize, blurPx, rot).b;
                float3 col = float3(cr, cg, cb);
            #else
                float3 col = blurAt(px + dir * mag, lensSize, blurPx, rot);
            #endif

                // Bão hòa + tint thích ứng (sáng/tối) + scrim cho biến thể Clear
                float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
                col = lerp(float3(luma, luma, luma), col, Opt.w);

                float4 tint = lerp(TintDark, TintLight, Adapt.x);
                col = lerp(col, tint.rgb, tint.a);
                col = lerp(col, float3(0.0, 0.0, 0.0), Adapt.w);

                // Ánh sáng viền: mặt hướng nguồn sáng sáng hơn, mặt đối diện có phản xạ yếu
                float2 L   = float2(cos(Light.w), -sin(Light.w));
                float ndl  = dot(nrm, L);
                float rimM = pow(u, 2.5) * Adapt.y * thick;
                float lit  = rimM * (0.30 + 0.70 * saturate(ndl * 0.5 + 0.5));
                float back = rimM * 0.25 * saturate(-ndl);
                col += lit * 0.55 + back * 0.30;

                // Đường viền mảnh bên trong
                float ring = saturate(1.0 - abs(sd + 0.75) / 1.1);
                col += ring * (0.16 + 0.50 * saturate(ndl * 0.5 + 0.5)) * Adapt.y;

                // Điểm sáng theo con trỏ, uốn cong theo hướng pháp tuyến gần mép
                float2 sp   = Light.xy;
                float2 dsp  = px - sp;
                float sigma = max(min(b.x, b.y) * 0.9, 24.0);
                float spec  = exp(-dot(dsp, dsp) / (sigma * sigma)) * Light.z;
                float2 toP  = normalize(sp - lensSize * 0.5 + 1e-4);
                float facing = saturate(dot(nrm, toP));
                col += spec * (0.08 + 0.92 * u * facing) * 0.55;

                // Dither chống sọc màu trên nền tối
                col += (hash12(px + Adapt.z) - 0.5) * (2.0 / 255.0);

                return float4(saturate(col) * cover, cover);
            }
            """;
    }
}
