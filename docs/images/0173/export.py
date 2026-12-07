import json, os, hashlib, traceback
from pathlib import Path
import renderdoc as rd
root=Path(os.environ.get("ATLANTIS_BISTRO_DOF_STUDY","D:/bistro-dof-study"))
log=(root/"replay.log").open("w")
reports={}
try:
 for tag,path,items in [
  ("unity","D:/BistroUnity/Logs/RenderDoc/Bistro-GameView-DX11.rdc",[
   ("unity-before",36441,23571),("unity-coc",36464,23698),
   ("unity-after",36621,23588),("unity-display",36737,15336)]),
  ("atlantis","D:/bistro-unity-match/rdc-shadow-shift/atlantis-closeup_frame136.rdc",[
   ("atl-depth",43541,8694),("atl-depth-after-transparency",47359,8694),
   ("atl-opaque-hdr",43541,8698),("atl-hdr",47359,8698),("atl-display",47374,8674)])]:
  cap=rd.OpenCaptureFile()
  assert cap.OpenFile(path,"",None)==rd.ResultCode.Succeeded
  status, v=cap.OpenCapture(rd.ReplayOptions(),None)
  assert status==rd.ResultCode.Succeeded
  textures={int(str(x.resourceId).split("::")[-1]):x for x in v.GetTextures()}
  for name,eid,key in items:
   tx=textures[key]
   v.SetFrameEvent(eid,False)
   raw=v.GetTextureData(tx.resourceId,rd.Subresource())
   (root/(name+".raw")).write_bytes(raw)
   reports[name]=dict(path=path,event=eid,resource=key,format=tx.format.Name(),width=tx.width,height=tx.height,bytes=len(raw),sha256=hashlib.sha256(raw).hexdigest())
   print(name,reports[name],file=log,flush=True)
  v.Shutdown()
  cap.Shutdown()
 (root/"replay.json").write_text(json.dumps(reports,indent=2))
except Exception:
 traceback.print_exc(file=log)
finally:
 log.close()
 os._exit(0)
