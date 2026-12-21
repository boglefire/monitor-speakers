"""모니터 스피커 아이콘(app.ico)을 만든다: 두 모니터 화면에 왼쪽 '((' · 오른쪽 '))' 소리 물결.
크기마다 4배로 그린 뒤 줄여서 작은 크기(16px)에서도 또렷하게 한다.  python tools/make_icon.py"""
from PIL import Image, ImageDraw
import sys

BLUE = (0, 103, 192, 255)      # 설정 창 강조색과 같은 파랑
LIGHT = (90, 170, 255, 255)
WHITE = (255, 255, 255, 255)
DARK = (40, 48, 60, 255)

def draw(size):
    S = size * 4
    im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    u = S / 32.0                      # 32칸 격자 기준
    def R(x0, y0, x1, y1): return [x0 * u, y0 * u, x1 * u, y1 * u]
    for i, (x0, x1) in enumerate(((0.5, 15.0), (17.0, 31.5))):
        # 화면
        d.rounded_rectangle(R(x0, 6, x1, 22), radius=2.2 * u, fill=BLUE, outline=DARK, width=max(1, int(1.2 * u)))
        d.rounded_rectangle(R(x0 + 1.6, 7.6, x1 - 1.6, 20.4), radius=1.2 * u, fill=LIGHT)
        # 받침
        cx = (x0 + x1) / 2
        d.rectangle(R(cx - 1.2, 22, cx + 1.2, 26), fill=DARK)
        d.rounded_rectangle(R(cx - 4.5, 26, cx + 4.5, 28.5), radius=1.0 * u, fill=DARK)
        # 소리 물결: 왼쪽 화면은 왼쪽으로, 오른쪽 화면은 오른쪽으로 퍼짐
        cy = 14
        w = max(1, int(1.7 * u))
        for k, r in enumerate((3.6, 6.6)):
            if i == 0:
                ox = x1 - 4.2
                box = R(ox - r, cy - r, ox + r, cy + r)
                d.arc(box, start=140, end=220, fill=WHITE, width=w)
            else:
                ox = x0 + 4.2
                box = R(ox - r, cy - r, ox + r, cy + r)
                d.arc(box, start=-40, end=40, fill=WHITE, width=w)
        # 물결 중심 점
        ox = x1 - 4.2 if i == 0 else x0 + 4.2
        d.ellipse(R(ox - 1.3, cy - 1.3, ox + 1.3, cy + 1.3), fill=WHITE)
    return im.resize((size, size), Image.LANCZOS)

sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
imgs = [draw(s) for s in sizes]
out = sys.argv[1] if len(sys.argv) > 1 else "MonitorSpeakers/app.ico"
imgs[-1].save(out, format="ICO", sizes=[(s, s) for s in sizes], append_images=imgs[:-1])
draw(256).save("tools/icon_preview.png")
strip = Image.new("RGBA", (sum(sizes[:6]) + 70, 64), (255, 255, 255, 255)); x = 5
for im in imgs[:6]: strip.alpha_composite(im, (x, 5)); x += im.width + 10
strip.save("tools/icon_small.png")
print("ok", out)
