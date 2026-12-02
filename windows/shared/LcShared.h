#pragma once
#include <cstdint>

// Shared-memory frame slot between LinkCam.exe (writer) and the virtual cameras (readers).
//
// Windows 11 (Media Foundation virtual camera): the media source runs inside the Frame Server service
// (session 0, LOCAL SERVICE, which may create Global objects). It creates LC_SHM_NAME with a DACL that
// lets the user's LinkCam.exe open it; LinkCam.exe keeps retrying until a camera app opens the camera.
//
// Windows 10 (DirectShow filter): the filter runs inside the camera app, in the user's session.
// LinkCam.exe creates LC_SHM_LOCAL_NAME at startup and the filter opens it.
//
// LinkCam.exe writes every frame to both sections (when they exist).
// Layout must match windows/LinkCam.App/Media/VirtualCameraSink.cs.

#define LC_SHM_NAME L"Global\\LinkCamVCamFrame_v1"
#define LC_SHM_LOCAL_NAME L"Local\\LinkCamFrame_v1"
#define LC_FRAME_MAGIC 0x4643564Cu // "LVCF"
#define LC_FRAME_VERSION 1u
#define LC_MAX_WIDTH 1920u
#define LC_MAX_HEIGHT 1920u
#define LC_HEADER_SIZE 64u
#define LC_DATA_CAPACITY (LC_MAX_WIDTH * LC_MAX_HEIGHT * 3u / 2u)
#define LC_SHM_SIZE (LC_HEADER_SIZE + LC_DATA_CAPACITY)

#define LC_FLAG_PAUSED 0x1u // phone paused (app in background) - frame is the last image, dimmed by the writer

#pragma pack(push, 8)
struct LcFrameHeader
{
	uint32_t magic;            // 0
	uint32_t version;          // 4
	volatile int64_t seq;      // 8  odd while the writer is copying, even when stable
	uint32_t width;            // 16 NV12, tightly packed (stride == width), even
	uint32_t height;           // 20 even
	int64_t timestamp;         // 24 100-ns units, writer clock
	volatile int64_t writerTick; // 32 GetTickCount64() at last write (system-wide clock)
	uint32_t flags;            // 40
	uint32_t reserved[5];      // 44..63
};
#pragma pack(pop)

static_assert(sizeof(LcFrameHeader) == LC_HEADER_SIZE, "header must be 64 bytes");
