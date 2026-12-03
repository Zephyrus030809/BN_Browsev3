using System;
using System.IO;
using System.Linq;
using System.Globalization;

namespace LocalMediaBrowser
{
    public partial class MainWindow
    {
        // ════════════════════════ TRANG THẺ MỚI (VisionOS Liquid Glass, chạy cục bộ) ════════════════════════
        // Lưu ý: Vòng đời đa thẻ (CreateNewTab, SwitchToTab, CloseTabInternal, HandleNewWindowRequested)
        // được quản lý tại MainWindow.Tabs.cs (mỗi thẻ sở hữu một WebView2CompositionControl độc lập).
        //
        // Bản cũ tải ảnh nền từ images.unsplash.com mỗi lần mở thẻ mới -> vi phạm yêu cầu "100% cục bộ,
        // không gửi thông tin ra server". Nay nền mặc định là gradient CSS thuần; ảnh người dùng chọn được
        // sao chép vào thư mục dữ liệu ứng dụng và phục vụ qua host ảo bn.assets (không dùng data: URI
        // vì NavigateToString giới hạn ~2MB nên ảnh lớn sẽ lỗi).

        private string? _customNtpBgFile;

        private static string AssetsDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BN_Browse", "Assets");

        private void LoadCustomNtpBackground()
        {
            try
            {
                if (!Directory.Exists(AssetsDir)) return;
                var f = Directory.EnumerateFiles(AssetsDir, "ntp-bg.*").FirstOrDefault();
                _customNtpBgFile = f == null ? null : Path.GetFileName(f);
            }
            catch { }
        }

        private void SetCustomNtpBackground(string sourcePath)
        {
            Directory.CreateDirectory(AssetsDir);

            foreach (var old in Directory.EnumerateFiles(AssetsDir, "ntp-bg.*"))
            {
                try { File.Delete(old); } catch { }
            }

            string name = "ntp-bg" + Path.GetExtension(sourcePath).ToLowerInvariant();
            File.Copy(sourcePath, Path.Combine(AssetsDir, name), true);
            _customNtpBgFile = name;
        }

        private const string NewTabTemplate = """
            <!DOCTYPE html>
            <html lang='vi'>
            <head>
            <meta charset='UTF-8'>
            <meta name='color-scheme' content='dark'>
            <title>Thẻ mới</title>
            <style>
              * { box-sizing: border-box; margin: 0; padding: 0; font-family: -apple-system, BlinkMacSystemFont, 'SF Pro Display', 'Segoe UI', sans-serif; }
              html, body { width: 100%; height: 100%; overflow: hidden; background: #070A12; color: #F8FAFC; }
              .backdrop {
                position: fixed; inset: -4%; z-index: 0;
                background: radial-gradient(circle at 22% 24%, rgba(56,189,248,0.30), transparent 46%),
                            radial-gradient(circle at 78% 76%, rgba(168,85,247,0.28), transparent 52%),
                            radial-gradient(circle at 60% 18%, rgba(16,185,129,0.14), transparent 40%),
                            linear-gradient(160deg, rgba(8,12,22,0.72), rgba(7,10,18,0.92))%%BGIMG%%;
                will-change: transform;
              }
              .stage { position: relative; z-index: 1; width: 100%; height: 100%; display: flex; align-items: center; justify-content: center; padding: 32px; perspective: 1100px; }
              .container { width: 100%; max-width: 720px; text-align: center; will-change: transform; }
              .private-tag {
                display: inline-block; margin-bottom: 12px; padding: 5px 14px; border-radius: 999px;
                background: rgba(168,85,247,0.22); border: 1px solid rgba(192,132,252,0.45);
                color: #E9D5FF; font-size: 12px; font-weight: 600; letter-spacing: 0.3px;
              }
              .clock {
                font-size: 72px; font-weight: 700; letter-spacing: -2.6px; line-height: 1.05;
                background: linear-gradient(180deg, #FFFFFF 0%, rgba(255,255,255,0.62) 100%);
                -webkit-background-clip: text; -webkit-text-fill-color: transparent;
                margin-bottom: 26px; user-select: none;
              }
              .liquid-glass {
                position: relative; overflow: hidden;
                background: rgba(255,255,255,0.085);
                backdrop-filter: blur(32px) saturate(200%);
                -webkit-backdrop-filter: blur(32px) saturate(200%);
                border-radius: 28px;
                corner-shape: squircle;                 /* góc liên tục nếu runtime hỗ trợ, bỏ qua nếu không */
                border: 1px solid rgba(255,255,255,0.16);
                border-top: 1.5px solid rgba(255,255,255,0.52);
                box-shadow: inset 0 1px 1px rgba(255,255,255,0.34), 0 22px 50px rgba(0,0,0,0.45);
                will-change: transform;
              }
              .liquid-glass::before {
                content: ''; position: absolute; inset: 0; pointer-events: none;
                background: radial-gradient(280px circle at var(--mx, 50%) var(--my, 50%), rgba(255,255,255,0.20), transparent 65%);
                opacity: var(--glint, 0);
                transition: opacity %%SEC%%s %%EASE%%;     /* cùng đường cong spring với phía WPF */
              }
              .search-bar { display: flex; align-items: center; padding: 6px 8px 6px 24px; margin-bottom: 30px; }
              .search-bar input { flex: 1; background: transparent; border: none; outline: none; color: #FFFFFF; font-size: 16px; height: 44px; }
              .search-bar input::placeholder { color: rgba(255,255,255,0.48); }
              .search-bar button {
                background: rgba(255,255,255,0.18); color: white; border: 1px solid rgba(255,255,255,0.32);
                border-radius: 22px; padding: 10px 24px; font-size: 14px; font-weight: 600; cursor: pointer;
                transition: background %%SEC%%s %%EASE%%, transform %%SEC%%s %%EASE%%;
              }
              .search-bar button:hover { background: rgba(255,255,255,0.3); transform: scale(1.04); }
              .search-bar button:active { background: rgba(255,255,255,0.38); transform: scale(0.94); }
              .shortcuts { display: flex; justify-content: center; gap: 18px; flex-wrap: wrap; margin-bottom: 34px; }
              .tile { width: 102px; padding: 16px 10px; border-radius: 24px; text-decoration: none; color: #F1F5F9; display: flex; flex-direction: column; align-items: center; gap: 9px; }
              .tile-icon { width: 40px; height: 40px; border-radius: 14px; display: flex; align-items: center; justify-content: center; background: rgba(255,255,255,0.12); border-top: 1px solid rgba(255,255,255,0.35); font-size: 19px; }
              .tile span { font-size: 12px; font-weight: 500; color: rgba(255,255,255,0.82); }
              .stats-pill { display: inline-flex; gap: 26px; padding: 12px 28px; border-radius: 22px; font-size: 12.5px; color: rgba(255,255,255,0.75); }
              .stats-pill b { color: #7DD3FC; font-size: 14px; }
              @media (prefers-reduced-motion: reduce) { .liquid-glass::before { transition: none; } }
            </style>
            </head>
            <body>
              <div class='backdrop' id='bg'></div>
              <div class='stage'>
                <div class='container' id='fg'>
                  %%BADGE%%
                  <div class='clock' id='clk'>00:00</div>

                  <form class='liquid-glass search-bar spring-card' id='sf'>
                    <input id='q' type='text' placeholder='Tìm kiếm với Google hoặc nhập địa chỉ web...' autofocus/>
                    <button type='submit'>Google</button>
                  </form>

                  <div class='shortcuts'>
                    <a class='liquid-glass tile spring-card' href='https://www.google.com'><div class='tile-icon'>G</div><span>Google</span></a>
                    <a class='liquid-glass tile spring-card' href='https://www.youtube.com'><div class='tile-icon'>▶</div><span>YouTube</span></a>
                    <a class='liquid-glass tile spring-card' href='https://mypikpak.com'><div class='tile-icon'>☁</div><span>PikPak</span></a>
                    <a class='liquid-glass tile spring-card' href='https://bitmovin.com/demos/stream-test'><div class='tile-icon'>◈</div><span>Stream Test</span></a>
                  </div>

                  <div class='liquid-glass stats-pill spring-card'>
                    <div>Đã chặn <b>%%ADS%%</b> quảng cáo</div>
                    <div>Tiết kiệm <b>%%MB%% MB</b> dữ liệu</div>
                  </div>
                </div>
              </div>
              <script>
                const updateClock = () => {
                  document.getElementById('clk').innerText = new Date().toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' });
                };
                updateClock(); setInterval(updateClock, 1000);

                const bnGo = (v) => {
                  v = (v || '').trim();
                  if (!v) return;
                  let u;
                  if (/^[a-z][a-z0-9+.\-]*:\/\//i.test(v)) u = v;
                  else if (/^(localhost|\d{1,3}(\.\d{1,3}){3})(:\d+)?([\/?#].*)?$/i.test(v)) u = 'http://' + v;
                  else if (v.includes('.') && !/\s/.test(v)) u = 'https://' + v;
                  else u = 'https://www.google.com/search?q=' + encodeURIComponent(v);
                  location.href = u;
                };
                document.getElementById('sf').addEventListener('submit', (e) => { e.preventDefault(); bnGo(document.getElementById('q').value); });

                // ── Spring Apple HIG (response / dampingFraction), chia nhỏ bước 1/240s, NGỦ khi mọi spring đã dừng ──
                const makeSpring = (initial, response, damping) => {
                  const w = (2 * Math.PI) / response;
                  return { x: initial, v: 0, t: initial, k: w * w, c: 2 * damping * w };
                };
                const stepSpring = (s, dt) => {
                  const n = Math.max(1, Math.ceil(dt * 240)), h = dt / n;
                  for (let i = 0; i < n; i++) {
                    s.v += (-s.k * (s.x - s.t) - s.c * s.v) * h;
                    s.x += s.v * h;
                  }
                };
                const isSettled = (s) => Math.abs(s.x - s.t) < 0.0005 && Math.abs(s.v) < 0.005;

                const bg = document.getElementById('bg');
                const fg = document.getElementById('fg');
                const px = makeSpring(0, 0.55, 0.88), py = makeSpring(0, 0.55, 0.88);

                const cards = Array.from(document.querySelectorAll('.spring-card')).map((el) => {
                  const st = { el, scale: makeSpring(1, 0.30, 0.70), y: makeSpring(0, 0.35, 0.82), hovered: false };
                  const rest = () => { st.scale.t = st.hovered ? 1.035 : 1.0; st.y.t = st.hovered ? -3 : 0; wake(); };
                  el.addEventListener('pointerenter', () => { st.hovered = true; el.style.setProperty('--glint', '1'); rest(); });
                  el.addEventListener('pointerleave', () => { st.hovered = false; el.style.setProperty('--glint', '0'); rest(); });
                  el.addEventListener('pointermove', (e) => {
                    const r = el.getBoundingClientRect();
                    el.style.setProperty('--mx', (e.clientX - r.left) + 'px');
                    el.style.setProperty('--my', (e.clientY - r.top) + 'px');
                  });
                  el.addEventListener('pointerdown', () => { st.scale.t = 0.95; st.y.t = 1; wake(); });
                  el.addEventListener('pointerup', rest);
                  return st;
                });

                window.addEventListener('pointermove', (e) => {
                  px.t = (e.clientX / window.innerWidth - 0.5) * 2;
                  py.t = (e.clientY / window.innerHeight - 0.5) * 2;
                  wake();
                });

                let running = false, last = 0;
                const wake = () => { if (!running) { running = true; last = performance.now(); requestAnimationFrame(tick); } };
                const tick = (now) => {
                  const dt = Math.min((now - last) / 1000, 0.033);
                  last = now;
                  stepSpring(px, dt); stepSpring(py, dt);
                  bg.style.transform = `translate3d(${-px.x * 14}px, ${-py.x * 10}px, 0) scale(1.04)`;
                  fg.style.transform = `translate3d(${px.x * 5}px, ${py.x * 4}px, 0)`;
                  let active = !(isSettled(px) && isSettled(py));
                  for (const c of cards) {
                    stepSpring(c.scale, dt); stepSpring(c.y, dt);
                    c.el.style.transform = `translate3d(0, ${c.y.x.toFixed(2)}px, 0) scale(${c.scale.x.toFixed(4)})`;
                    if (!(isSettled(c.scale) && isSettled(c.y))) active = true;
                  }
                  if (active) requestAnimationFrame(tick); else running = false;
                };
              </script>
            </body>
            </html>
            """;

        /// <summary>Dựng trang thẻ mới vào WebView của một thẻ cụ thể (thẻ nền cũng được, không chỉ thẻ đang chọn).</summary>
        private void RenderNewTabPage(TabWebViewHost host)
        {
            var core = host.Core;
            if (core == null || host.IsClosed) return;

            host.Tab.Url = "bn://newtab";
            host.Tab.Title = "Thẻ mới";
            if (IsActive(host))
            {
                TxtUrl.Text = "bn://newtab";
                UpdateBookmarkIconState("bn://newtab");
            }

            double mbSaved = Math.Round(_adsBlockedCount * 0.05, 1);
            string badge = _isPrivateWindow ? "<div class='private-tag'>Chế độ Riêng tư</div>" : "";

            string bgImage = _customNtpBgFile == null
                ? string.Empty
                : $", url('https://bn.assets/{Uri.EscapeDataString(_customNtpBgFile)}?v={DateTime.Now.Ticks}') center/cover no-repeat";

            var (easing, seconds) = SpringParameters.Smooth.ToCssTransition(36);

            string html = NewTabTemplate
                .Replace("%%BGIMG%%", bgImage)
                .Replace("%%BADGE%%", badge)
                .Replace("%%ADS%%", _adsBlockedCount.ToString(CultureInfo.InvariantCulture))
                .Replace("%%MB%%", mbSaved.ToString("0.#", CultureInfo.InvariantCulture))
                .Replace("%%SEC%%", seconds.ToString("0.###", CultureInfo.InvariantCulture))
                .Replace("%%EASE%%", easing);

            core.NavigateToString(html);
        }
    }
}
