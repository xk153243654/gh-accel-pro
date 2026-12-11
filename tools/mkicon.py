from PIL import Image, ImageDraw
S=256
img=Image.new('RGBA',(S,S),(0,0,0,0))
d=ImageDraw.Draw(img)
# 圆角方块底
r=56
d.rounded_rectangle([8,8,S-8,S-8], radius=r, fill=(26,29,36,255))
# 顶部高光
d.rounded_rectangle([8,8,S-8,S//2], radius=r, fill=(38,42,52,255))
# 加速弧线（3道）
import math
cx,cy=S/2,S/2+14
colors=[(255,117,0,255),(255,150,60,235),(255,190,120,205)]
for i,(rr,w,col) in enumerate([(78,13,colors[0]),(60,11,colors[1]),(42,9,colors[2])]):
    d.arc([cx-rr,cy-rr,cx+rr,cy+rr], start=205, end=335, fill=col, width=w)
# 箭头
ax,ay=S/2-6,86
d.polygon([(ax,ay-8),(ax+30,ay+22),(ax+12,ay+22),(ax+12,ay+54),(ax-12,ay+54),(ax-12,ay+22),(ax-30,ay+22)], fill=(255,255,255,255))
# 底部圆点
d.ellipse([S/2-14,S-52,S/2+14,S-24], fill=(255,117,0,255))
img.save(r'D:\GitHub加速器\app.ico', sizes=[(256,256),(128,128),(64,64),(48,48),(32,32),(16,16)])
print('icon ok')