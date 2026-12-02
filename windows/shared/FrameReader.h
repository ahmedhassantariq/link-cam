#pragma once
#include <windows.h>
#include <vector>
#include "LcShared.h"

enum class LcPixel
{
	NV12,  // Y plane then interleaved UV plane, both with the given pitch
	RGB32, // BGRX; pass a negative pitch (and a pointer to the last row) for bottom-up DIBs
	YUY2,  // packed Y0 U Y1 V; pitch = bytes per row (>= width * 2)
	I420,  // Y plane (pitch), then U plane, then V plane (pitch / 2 each), contiguous
	RGB24, // BGR; negative pitch for bottom-up DIBs
};

// Reads the newest frame LinkCam.exe published in shared memory and renders it into a
// caller-provided buffer at the requested size/format (letterboxed, nearest-neighbour scaling).
// When no fresh frame is available it renders a "waiting for iPhone" placeholder.
// Shared by the Windows 11 Media Foundation source and the Windows 10 DirectShow filter.
class FrameReader
{
public:
	enum class Mode
	{
		MediaFoundation, // create/open the Global section (running inside the Frame Server service)
		DirectShow,      // open the Local section created by LinkCam.exe (running inside the camera app)
	};

	explicit FrameReader(Mode mode) : _mode(mode) {}
	~FrameReader();
	FrameReader(const FrameReader&) = delete;
	FrameReader& operator=(const FrameReader&) = delete;

	// Always fills the destination (frame or placeholder). Returns true if a real frame was drawn.
	bool Render(BYTE* dst, LONG pitch, LcPixel kind, UINT width, UINT height);

private:
	struct Section
	{
		HANDLE map = nullptr;
		BYTE* view = nullptr;
	};

	void EnsureMappings();
	static bool OpenSection(Section& s, const wchar_t* name, bool allowCreate, bool* created);
	static void CloseSection(Section& s);
	const BYTE* FreshestFrame();
	bool CopyFrame(const BYTE* section, BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh);
	void FillPlaceholder(BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh);
	// Generic row-based path for YUY2 / I420 / RGB24 (section == nullptr draws the placeholder).
	bool RenderRows(const BYTE* section, BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh);
	BYTE PlaceholderLuma(UINT x, UINT y, UINT dw, UINT dh) const;
	void BuildMaps(UINT sw, UINT ow);

	Mode _mode;
	Section _global;
	Section _local;
	ULONGLONG _lastAttempt = 0;
	ULONGLONG _frameCount = 0;
	std::vector<UINT> _xmap;
	std::vector<UINT> _xmapUV;
	UINT _mapSw = 0;
	UINT _mapOw = 0;
	std::vector<BYTE> _rowY;
	std::vector<BYTE> _rowU;
	std::vector<BYTE> _rowV;
};
