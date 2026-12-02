#pragma once
#include "LcShared.h"

// Reads the latest frame published by LinkCam.exe through shared memory and writes it into
// Media Foundation samples (NV12 or RGB32), letterboxing/scaling to the format the camera app chose.
// When no phone is connected it produces a "waiting" placeholder image.
class FrameSource
{
public:
	FrameSource() = default;
	~FrameSource();
	FrameSource(const FrameSource&) = delete;
	FrameSource& operator=(const FrameSource&) = delete;

	HRESULT Fill(IMFSample* sample, REFGUID format, UINT width, UINT height);

private:
	void EnsureMapping();
	bool CopyFrame(BYTE* dst, LONG pitch, REFGUID format, UINT dw, UINT dh);
	void FillPlaceholder(BYTE* dst, LONG pitch, REFGUID format, UINT dw, UINT dh);
	void BuildMaps(UINT sw, UINT ow);

	HANDLE _map = nullptr;
	BYTE* _view = nullptr;
	ULONGLONG _lastAttempt = 0;
	ULONGLONG _frameCount = 0;
	std::vector<UINT> _xmap;
	std::vector<UINT> _xmapUV;
	UINT _mapSw = 0;
	UINT _mapOw = 0;
};
