from pathlib import Path
import json
import numpy as np
from PIL import Image, ImageDraw, ImageFont

root = Path(__file__).resolve().parent
w,h = 691,343
shape = (h,w)
coef = np.array([.2126,.7152,.0722], dtype=np.float32)
rects = {"door":(356,150,410,216), "wall":(367,87,427,134),
         "paint":(467,126,495,154), "handlebar":(416,100,472,169)}
focal_boxes = {"highlight":(471,140,478,147)}
near,far = .1,100.
fov = 19.2647
exposure = 2**2.25
y,x = np.indices(shape)

def raw(name,dtype,channels=1):
    return np.fromfile(root/(name+".raw"),dtype).reshape(shape if channels == 1 else (*shape,channels))

def unity_hdr(name):
    pix = raw(name,"<u4")[::-1]
    def channel(offset,m):
        bits = (pix >> offset) & ((1<<(m+5))-1)
        exp = (bits>>m).astype(np.int32)
        mant = (bits & ((1<<m)-1))/(1<<m)
        return np.where(exp>0,np.ldexp(1+mant,exp-15),np.ldexp(mant,-14))
    return np.stack([channel(0,6),channel(11,6),channel(22,5)],axis=-1)

def smooth(lo,hi,value):
    slope = np.clip((value-lo)/(hi-lo),0,1)
    return slope*slope*(3-2*slope)

def crop(image,box):
    x0,y0,x1,y1=box
    return image[y0:y1,x0:x1]

def ratio(a,b):
    return float(100*(b/a-1))

def summary(image,box):
    l = crop(image,box)@coef
    a,b,c = l[:-2],l[1:-1],l[2:]
    sx = (a[:,2:]-a[:,:-2]+2*(b[:,2:]-b[:,:-2])+c[:,2:]-c[:,:-2])/8
    sy = (c[:,:-2]-a[:,:-2]+2*(c[:,1:-1]-a[:,1:-1])+c[:,2:]-a[:,2:])/8
    return float(l.mean()),float(np.hypot(sx,sy).mean()/l.mean())

def srgb(img):
    img=np.maximum(0,img)
    ldr=img/(1+img)
    return np.rint(np.clip(np.where(ldr < .0031308,12.92*ldr,1.055*ldr**(1/2.4)-.055),0,1)*255).astype(np.uint8)

unity_before,unity_after=[unity_hdr("unity-"+name) for name in ("before","after")]
coc_unity=raw("unity-coc","<f2")[::-1]
depth=raw("atl-depth","<f4")
z=near*far/(far-(far-near)*depth)
opaque=raw("atl-opaque-hdr","<f2",4)[:,:,:3].astype(np.float32)
final_hdr=raw("atl-hdr","<f2",4)[:,:,:3].astype(np.float32)
transparent=(final_hdr!=opaque).any(axis=2)
assert np.array_equal(depth,raw("atl-depth-after-transparency","<f4"))
display_off=srgb(final_hdr*exposure)
captured=raw("atl-display","u1",4)[:,:,:3][:,:,::-1]
error=np.abs(captured.astype(int)-display_off.astype(int))
assert error.max() <= 1
unity_display=raw("unity-display","u1",4)[:,:,:3]

# Fixed 4 + 4 + 4 disk taps. Scale the integer step with viewport height.
# Use matched point depth/color reads and smoothly fade tap weights.
axial=((1,0),(0,1),(-1,0),(0,-1))
diagonal=((1,1),(-1,1),(-1,-1),(1,-1))
taps=[(a,b,.70) for a,b in axial]+[(a,b,.65) for a,b in diagonal]+[(2*a,2*b,.45) for a,b in axial]
step=max(1,round(h/343))
def gather(focus,falloff,cap,guard):
    # falloff is an inverse-metre range. Cap is in units of reference
    # pixels at h=343. Smooth subpixel start softens the first integer tap.
    valid=np.isfinite(z)&(depth<1)
    t=np.clip((1/focus-1/z)/falloff,0,1)
    radius=np.where(valid,cap*t,0)
    mix=smooth(.55,1.8,radius)
    acc=opaque.copy()
    denom=np.ones_like(z)
    bad=np.zeros_like(z)
    for ox,oy,weight in taps:
        xx=x+step*ox
        yy=y+step*oy
        inside=(xx>=0)&(xx<w)&(yy>=0)&(yy<h)
        xx=np.clip(xx,0,w-1)
        yy=np.clip(yy,0,h-1)
        relative=np.maximum(0,(z-z[yy,xx])/np.maximum(z,near))
        distance=np.hypot(step*ox,step*oy)*343/h
        wgt=weight*smooth(distance-.60,distance+.60,radius)*(inside&valid[yy,xx])
        if guard:
            wgt=wgt*smooth(.35,.75,radius[yy,xx]/np.maximum(radius,1e-6))*(1-smooth(.06,.18,relative))
        bad+=wgt*(relative>=.18)
        denom+=wgt
        acc+=opaque[yy,xx]*wgt[...,None]
    blurred=opaque + mix[...,None]*(acc/denom[...,None]-opaque)
    return blurred,radius,mix*bad/denom

unity={}
for name,box in rects.items():
    a,b=[summary(img,box) for img in (unity_before,unity_after)]
    unity[name]=dict(before=a,after=b,edge_pct=ratio(a[1],b[1]),y_pct=ratio(a[0],b[0]),
                     coc_median=float(np.median(crop(coc_unity,box))))
    print("Unity",name,unity[name])

def trial(focus,falloff,cap,guard):
    blurred,radius,bad=gather(focus,falloff,cap,guard)
    # Keep visible transparent pixels unchanged in this offline proxy. A
    # runtime implementation instead draws the existing blends after DoF.
    simulated=np.where(transparent[...,None],final_hdr,blurred)
    regions={}
    for name,box in rects.items():
        a,b=[summary(img,box) for img in (final_hdr,simulated)]
        regions[name]=dict(before=a,after=b,edge_pct=ratio(a[1],b[1]),y_pct=ratio(a[0],b[0]),
                           z_median=float(np.median(crop(z,box))),coc_median=float(np.median(crop(radius,box))))
    return simulated, regions, radius, bad

if __name__=="__main__":
    import sys
    if len(sys.argv)==2 and sys.argv[1]=="sweep":
        for cap in (1.25,1.6,1.8,2,2.3,2.65,3,3.5):
            im,res,r,b=trial(6,.15,cap,True)
            print(cap,[(s,round(v['edge_pct'],2),round(v['y_pct'],2),round(v['coc_median'],2)) for s,v in res.items()])
    else:
        print("exposure",exposure,"Off reconstruction MAE and max",error.mean(),error.max())
        print("depth",[(n,np.percentile(crop(z,b),[10,50,90]).tolist()) for n,b in rects.items()])

        tuned=dict(focus=6.0,falloff=.15,cap=1.32)
        guarded,regions,radius,_=trial(**tuned,guard=True)
        unguarded,unprotected,_,bad=trial(**tuned,guard=False)
        display_on=srgb(guarded*exposure)
        display_bad=srgb(unguarded*exposure)
        highlight=crop(final_hdr,focal_boxes["highlight"])
        after_highlight=crop(guarded,focal_boxes["highlight"])
        edge=rects["handlebar"]
        vulnerable=(crop(bad,edge)>0)&~crop(transparent,edge)
        amplitude=np.max(np.abs(crop(display_on,edge).astype(int)-crop(display_bad,edge).astype(int)),axis=2)
        front=(crop(z,edge)<=tuned["focus"])&~crop(transparent,edge)
        off_on=np.max(np.abs(crop(display_on,edge).astype(int)-crop(display_off,edge).astype(int)),axis=2)
        metrics=dict(resolution=[w,h],fov=fov,exposure_ev=2.25,parameters=tuned,
            unity=unity,atlantis=regions,ungated=unprotected,rects=rects,highlight_rect=focal_boxes["highlight"],
            highlight_hdr_changed_rgb_pixels=int((highlight!=after_highlight).any(axis=2).sum()),
            highlight_mean_y=[float((im@coef).mean()) for im in (highlight,after_highlight)],
            atlantis_off_vs_captured_rgb8_mae=float(error.mean()),atlantis_off_vs_captured_rgb8_max=int(error.max()),
            atl_transparent_pixels=int(transparent.sum()),
            transparent_pixels_by_crop={label:int(crop(transparent,box).sum()) for label,box in rects.items()},
            handlebar_focus_count=int(front.sum()),handlebar_focus_max_delta_rgb8=int(off_on[front].max()),
            handlebar_background_vulnerable_count=int(vulnerable.sum()),
            handlebar_guarded_vs_ungated_p95_delta_rgb8=float(np.percentile(amplitude[vulnerable],95)),
            handlebar_guarded_vs_ungated_max_delta_rgb8=int(amplitude[vulnerable].max()),
            ungated_nearer_weight_max=float(crop(bad,edge)[vulnerable].max()))
        (root/"metrics.json").write_text(json.dumps(metrics,indent=2)+"\n")
        print(json.dumps(metrics,indent=2))

        font=ImageFont.truetype("C:/Windows/Fonts/segoeui.ttf",19)
        small=ImageFont.truetype("C:/Windows/Fonts/segoeui.ttf",16)
        panels=[("Unity captured E36737",unity_display),("Atlantis Off (HDR replay)",display_off),
                ("Atlantis On (offline)",display_on)]
        full=Image.new("RGB",(w*3+48,h+84),(22,26,32))
        draw=ImageDraw.Draw(full)
        draw.text((12,8),"Bistro close-up  |  691 × 343  |  19.2647° vertical FOV",font=font,fill="white")
        for i,(label,data) in enumerate(panels):
            X=12+i*(w+12)
            draw.text((X,39),label,font=font,fill="white")
            full.paste(Image.fromarray(data),(X,69))
        full.save(root/"01-full.jpg",quality=94,subsampling=0)

        columns=[("Unity HDR before E36441",srgb(unity_before*2)),("Unity HDR after E36621",srgb(unity_after*2)),
                 ("Atlantis Off",display_off),("Atlantis On",display_on)]
        pic=Image.new("RGB",(892,795),(22,26,32))
        draw=ImageDraw.Draw(pic)
        for i,(label,data) in enumerate(columns):
            X=12+i*220
            draw.text((X,14),label,font=small,fill="white")
        for j,(name,box) in enumerate(rects.items()):
            Y=51+j*181
            for i,(label,data) in enumerate(columns):
                X=12+i*220
                roi=Image.fromarray(crop(data,box))
                scale=min(4,198/roi.width,133/roi.height)
                size=(round(scale*roi.width),round(scale*roi.height))
                draw.text((X,Y),name.title(),font=small,fill="white")
                pic.paste(roi.resize(size,Image.Resampling.NEAREST),(X,Y+25))
                u=unity[name]
                a=regions[name]
                values=(u["before"][1],u["after"][1],a["before"][1],a["after"][1])
                draw.text((X,Y+158),f"Sobel/Y {values[i]:.5f}",font=small,fill="white")
        pic.save(root/"02-crops.png")

        focus_img=Image.new("RGB",(884,318),(22,26,32))
        draw=ImageDraw.Draw(focus_img)
        for i,(label,data) in enumerate([("Atlantis Off",display_off),("On, depth rejection",display_on),
                                       ("On, depth rejection removed",display_bad)]):
            X=12+i*291
            draw.text((X,12),label,font=font,fill="white")
            roi=Image.fromarray(crop(data,edge))
            focus_img.paste(roi.resize((roi.width*4,roi.height*4),Image.Resampling.NEAREST),(X,39))
        focus_img.save(root/"03-edge.png")
