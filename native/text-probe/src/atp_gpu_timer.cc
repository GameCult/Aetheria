/* GPU timer for the Unity probe (prefix atp_). Loaded with LoadLibraryW; driven by CommandBuffer.IssuePluginEventAndData on the
 * main thread (SingleThreaded rendering). D3D11 is reached through COM vtables only: the device comes from a native texture
 * pointer (ID3D11DeviceChild::GetDevice), so no d3d11.dll import is needed. Imports KERNEL32 and msvcrt only.
 * Events: 0 init (data = ID3D11Texture2D*), 1 begin (data = slot), 2 end (data = slot), 3 resolve (data = slot). */
#define COBJMACROS
#include <d3d11.h>
#include <stdint.h>
#include <windows.h>

#define SLOTS 8
struct slot { ID3D11Query *dj = nullptr, *t0 = nullptr, *t1 = nullptr; uint64_t a = 0, b = 0, freq = 0; int32_t disjoint = 1, ok = 0; };
static ID3D11Device *g_dev;
static ID3D11DeviceContext *g_ctx;
static slot g_slot[SLOTS];

static ID3D11Query *mk(D3D11_QUERY q) {
  D3D11_QUERY_DESC d = {q, 0};
  ID3D11Query *r = nullptr;
  g_dev->CreateQuery(&d, &r);
  return r;
}

static bool spin(ID3D11Query *q, void *out, UINT n) {
  DWORD end = GetTickCount() + 5000;
  while (g_ctx->GetData(q, out, n, 0) != S_OK) if (GetTickCount() > end) return false;
  return true;
}

static void __stdcall on_event(int id, void *data) {
  intptr_t s = (intptr_t)data;
  if (id == 0) {
    if (g_ctx) return;
    ID3D11DeviceChild *tex = (ID3D11DeviceChild *)data;
    tex->GetDevice(&g_dev);
    if (!g_dev) return;
    g_dev->GetImmediateContext(&g_ctx);
    for (int i = 0; i < SLOTS; i++) { g_slot[i].dj = mk(D3D11_QUERY_TIMESTAMP_DISJOINT); g_slot[i].t0 = mk(D3D11_QUERY_TIMESTAMP); g_slot[i].t1 = mk(D3D11_QUERY_TIMESTAMP); }
    return;
  }
  if (!g_ctx || s < 0 || s >= SLOTS) return;
  slot &k = g_slot[s];
  if (id == 1) { g_ctx->Begin(k.dj); g_ctx->End(k.t0); }
  else if (id == 2) { g_ctx->End(k.t1); g_ctx->End(k.dj); }
  else if (id == 3) {
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj;
    k.ok = 0;
    g_ctx->Flush();
    if (spin(k.dj, &dj, sizeof dj) && spin(k.t0, &k.a, 8) && spin(k.t1, &k.b, 8)) { k.freq = dj.Frequency; k.disjoint = dj.Disjoint ? 1 : 0; k.ok = 1; }
  }
}

extern "C" {
__declspec(dllexport) void *atp_gpu_timer_callback(void) { return (void *)&on_event; }
/* Returns 1 when the slot's last resolve succeeded; ticks is t1 - t0, freq in Hz. */
__declspec(dllexport) int32_t atp_gpu_timer_read(int32_t slot_, uint64_t *ticks, uint64_t *freq, int32_t *disjoint) {
  if (slot_ < 0 || slot_ >= SLOTS) return 0;
  slot &k = g_slot[slot_];
  *ticks = k.b - k.a; *freq = k.freq; *disjoint = k.disjoint;
  return k.ok;
}
}
