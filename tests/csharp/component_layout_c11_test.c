#include <stddef.h>
#include <stdint.h>

/* Pure-C11 reference layout matching MixedLayoutComponent in Atlantis.Engine.Tests (Spec 0208 R1). */
typedef struct {
  float x;
  float y;
} C11Vec2;

typedef struct {
  float x;
  float y;
  float z;
} C11Vec3;

typedef struct {
  int32_t a;
  int16_t b;
  int16_t c;
  uint8_t d[8];
} C11Guid;

typedef struct {
  uint8_t tag;
  C11Vec2 v2;
  C11Vec3 v3;
  C11Guid id;
  double timestamp;
  uint8_t flags;
} C11MixedLayoutComponent;

_Static_assert(sizeof(C11MixedLayoutComponent) == 56, "C11MixedLayoutComponent size must be 56");
_Static_assert(offsetof(C11MixedLayoutComponent, tag) == 0, "tag offset must be 0");
_Static_assert(offsetof(C11MixedLayoutComponent, v2) == 4, "v2 offset must be 4");
_Static_assert(offsetof(C11MixedLayoutComponent, v3) == 12, "v3 offset must be 12");
_Static_assert(offsetof(C11MixedLayoutComponent, id) == 24, "id offset must be 24");
_Static_assert(offsetof(C11MixedLayoutComponent, timestamp) == 40, "timestamp offset must be 40");
_Static_assert(offsetof(C11MixedLayoutComponent, flags) == 48, "flags offset must be 48");

int main(void) {
  return 0;
}
