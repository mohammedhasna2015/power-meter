#include "smc.h"
#include <IOKit/IOKitLib.h>
#include <string.h>

typedef struct { UInt8 major, minor, build, reserved; UInt16 release; } Version;
typedef struct { UInt16 version, length; UInt32 cpu, gpu, mem; } Limits;
typedef struct { UInt32 size, type; UInt8 attributes; } KeyInfo;
typedef struct {
    UInt32 key; Version version; Limits limits; KeyInfo info;
    UInt8 result, status, command; UInt32 data32; UInt8 bytes[32];
} Param;
_Static_assert(sizeof(Param) == 80, "SMC parameter block must be 80 bytes");

static io_connect_t connection = 0;

static int call(Param *in, Param *out) {
    size_t size = sizeof(Param);
    if (IOConnectCallStructMethod(connection, 2, in, sizeof(Param), out, &size) != KERN_SUCCESS) return -1;
    return out->result == 0 ? 0 : -1;
}

static UInt32 fourcc(const char *s) {
    return ((UInt32)(UInt8)s[0] << 24) | ((UInt32)(UInt8)s[1] << 16) | ((UInt32)(UInt8)s[2] << 8) | (UInt8)s[3];
}

static int hex(char c) { return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1; }

int smc_read(const char *key, double *value) {
    if (!connection) {
        io_service_t service = IOServiceGetMatchingService(MACH_PORT_NULL, IOServiceMatching("AppleSMC"));
        if (!service) return -1;
        kern_return_t r = IOServiceOpen(service, mach_task_self(), 0, &connection);
        IOObjectRelease(service);
        if (r != KERN_SUCCESS) { connection = 0; return -1; }
    }
    Param in, out;
    memset(&in, 0, sizeof in); memset(&out, 0, sizeof out);
    in.key = fourcc(key);
    in.command = 9; // key info
    if (call(&in, &out)) return -1;
    UInt32 type = out.info.type, size = out.info.size;
    in.info.size = size;
    in.command = 5; // read value
    memset(&out, 0, sizeof out);
    if (call(&in, &out)) return -1;

    if (type == fourcc("flt ") && size == 4) {
        float f;
        memcpy(&f, out.bytes, 4);
        *value = f;
        return 0;
    }
    // Fixed point, "spXY" or "fpXY": big-endian, Y is the number of fraction bits.
    char a = (char)(type >> 24), b = (char)(type >> 16);
    int bits = hex((char)type);
    if ((a == 's' || a == 'f') && b == 'p' && size == 2 && bits >= 0) {
        UInt16 raw = (UInt16)((out.bytes[0] << 8) | out.bytes[1]);
        *value = (a == 's' ? (double)(SInt16)raw : (double)raw) / (double)(1 << bits);
        return 0;
    }
    return -1;
}
