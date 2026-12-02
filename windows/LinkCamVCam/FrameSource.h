#pragma once
#include "FrameReader.h"

// Media Foundation side of the Windows 11 virtual camera: writes the latest phone frame
// (from shared memory, see shared/FrameReader.h) into MF samples.
class FrameSource
{
public:
	HRESULT Fill(IMFSample* sample, REFGUID format, UINT width, UINT height);

private:
	FrameReader _reader{ FrameReader::Mode::MediaFoundation };
};
