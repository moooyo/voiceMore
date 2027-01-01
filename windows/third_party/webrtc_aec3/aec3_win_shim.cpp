// Windows MSVC build shim for ThirdParty/WebRTCAEC3/src/voicemore_aec3.cpp.
// Keeps ThirdParty/WebRTCAEC3/ completely unmodified while neutralizing GCC
// __attribute__ strictly during voicemore_aec3.h inclusion; DLL exports are
// controlled by voicemore_aec3.def.
#if defined(_MSC_VER) && !defined(__clang__)
#define __attribute__(x)
#include "../../../ThirdParty/WebRTCAEC3/include/voicemore_aec3.h"
#undef __attribute__
#endif
#include "../../../ThirdParty/WebRTCAEC3/src/voicemore_aec3.cpp"
