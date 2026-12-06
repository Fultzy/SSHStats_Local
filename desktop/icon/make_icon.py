import sys
from PIL import Image, ImageDraw
def lerp(a,b,t): return tuple(int(a[i]+(b[i]-a[i])*t) for i in range(len(a)))
def draw(size):
    S=1024; im=Image.new("RGBA",(S,S),(0,0,0,0)); d=ImageDraw.Draw(im)
    pad=40 if size>=32 else 0
    r=200 if size>=32 else 150
    # background gradient in a rounded square
    bg=Image.new("RGBA",(S,S)); bd=ImageDraw.Draw(bg)
    for y in range(S): bd.line([(0,y),(S,y)],fill=lerp((0x2a,0x30,0x3a,255),(0x15,0x18,0x1d,255),y/S))
    mask=Image.new("L",(S,S),0); ImageDraw.Draw(mask).rounded_rectangle([pad,pad,S-pad,S-pad],r,fill=255)
    im.paste(bg,(0,0),mask)
    if size>=32: d.rounded_rectangle([pad,pad,S-pad,S-pad],r,outline=(0x3b,0x43,0x50,255),width=14)
    # bars
    hs=[0.36,0.56,0.80] if size>=24 else [0.40,0.60,0.84]
    bw=190 if size>=24 else 220; gap=(S-2*pad-3*bw)/4 if size>=24 else (S-3*bw)/4
    left0=pad+gap if size>=24 else gap
    base=S-pad-150 if size>=24 else S-110
    top_area=base-(pad+130 if size>=24 else 110)
    cols=[(0x3d,0xd6,0xc6),(0x3d,0xc0,0xe0),(0x4a,0x9e,0xff)]
    for i,h in enumerate(hs):
        x=left0+i*(bw+gap); y=base-top_area*h/0.8*0.8/ max(hs)*max(hs)
        y=base-top_area*(h/max(hs))
        bar=Image.new("RGBA",(S,S)); bdr=ImageDraw.Draw(bar)
        for yy in range(int(y),int(base)+1):
            t=(yy-y)/max(1,base-y)
            bdr.line([(x,yy),(x+bw,yy)],fill=lerp(cols[i]+(255,),tuple(int(c*0.7) for c in cols[i])+(255,),t))
        m=Image.new("L",(S,S),0); ImageDraw.Draw(m).rounded_rectangle([x,y,x+bw,base],bw*0.22 if size>=24 else bw*0.12,fill=255)
        im.paste(bar,(0,0),m)
    return im.resize((size,size),Image.LANCZOS)
sizes=[16,20,24,32,40,48,64,128,256]
imgs=[draw(s) for s in sizes]
imgs[-1].save(sys.argv[1],format="ICO",sizes=[(s,s) for s in sizes],append_images=imgs[:-1])
draw(256).save(sys.argv[2])
big=Image.new("RGBA",(560,140),(30,34,40,255))
x=10
for s in [16,24,32,48,64,128]:
    big.paste(draw(s),(x,(140-s)//2),draw(s)); x+=s+20
big.save(sys.argv[3])
