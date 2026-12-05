# Release MSVC draw call excerpts

Previous ordinary draw call (d588c51d), which materializes and passes the unused AO pointer and receiver:

```text
  00000000000000A5: mov         rdx,r14
  00000000000000A8: mov         r8,qword ptr [rdi+20h]
  00000000000000AC: mov         qword ptr [rsp+48h],rcx
  00000000000000B1: mov         rax,qword ptr [rax]
  00000000000000B4: mov         r9,qword ptr [r9]
  00000000000000B7: mov         rcx,qword ptr [rdi+18h]
  00000000000000BB: mov         qword ptr [rsp+40h],r13
  00000000000000C0: mov         qword ptr [rsp+38h],r12
  00000000000000C5: mov         qword ptr [rsp+30h],rax
  00000000000000CA: mov         rax,qword ptr [rdi+38h]
  00000000000000CE: mov         qword ptr [rsp+28h],rax
  00000000000000D3: mov         rax,qword ptr [rdi+30h]
  00000000000000D7: mov         qword ptr [rsp+20h],rax
  00000000000000DC: mov         qword ptr [rsp+50h],r13
  00000000000000E1: mov         dword ptr [rsp+58h],r13d
  00000000000000E6: mov         dword ptr [rsp+5Ch],ebx
  00000000000000EA: call        ??$drawOne@$0A@$0A@@?A0xbbb729af@renderer@atlantis@@YAXAEAVCommandList@rhi@2@AEBUDrawItem@12@AEAVBuffer@42@PEBUEnvironmentLighting@12@AEAVShadowMap@42@AEAVSampler@42@PEBULocalShadowInput@12@PEBUPlanarReflectionInput@12@PEBUAmbientOcclusionInput@12@UAmbientOcclusionReceiver@12@@Z
  00000000000000EF: add         rbp,4
```

Corrected ordinary draw call (708babe1), whose argument list ends at the planar reflection input:

```text
  000000000000008C: mov         byte ptr [rdi+8],1
  0000000000000090: mov         rax,qword ptr [rbx+40h]
  0000000000000094: mov         rdx,rbp
  0000000000000097: mov         r9,qword ptr [rbx+28h]
  000000000000009B: mov         r8,qword ptr [rbx+20h]
  000000000000009F: mov         rcx,qword ptr [rbx+18h]
  00000000000000A3: mov         rax,qword ptr [rax]
  00000000000000A6: mov         r9,qword ptr [r9]
  00000000000000A9: mov         qword ptr [rsp+38h],r15
  00000000000000AE: mov         qword ptr [rsp+30h],rax
  00000000000000B3: mov         rax,qword ptr [rbx+38h]
  00000000000000B7: mov         qword ptr [rsp+28h],rax
  00000000000000BC: mov         rax,qword ptr [rbx+30h]
  00000000000000C0: mov         qword ptr [rsp+20h],rax
  00000000000000C5: call        ??$drawOne@$0A@$$V@?A0xbbb729af@renderer@atlantis@@YAXAEAVCommandList@rhi@2@AEBUDrawItem@12@AEAVBuffer@42@PEBUEnvironmentLighting@12@AEAVShadowMap@42@AEAVSampler@42@PEBULocalShadowInput@12@PEBUPlanarReflectionInput@12@@Z
  00000000000000CA: add         rsi,4
```
