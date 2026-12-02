#include "pch.h"
#include "FrameSource.h"

HRESULT FrameSource::Fill(IMFSample* sample, REFGUID format, UINT width, UINT height)
{
	RETURN_HR_IF_NULL(E_POINTER, sample);
	RETURN_HR_IF(E_INVALIDARG, !width || !height);

	wil::com_ptr_nothrow<IMFMediaBuffer> mediaBuffer;
	RETURN_IF_FAILED(sample->GetBufferByIndex(0, &mediaBuffer));

	wil::com_ptr_nothrow<IMF2DBuffer2> buffer2D;
	RETURN_IF_FAILED(mediaBuffer->QueryInterface(IID_PPV_ARGS(&buffer2D)));

	BYTE* scanline = nullptr;
	LONG pitch = 0;
	BYTE* start = nullptr;
	DWORD length = 0;
	RETURN_IF_FAILED(buffer2D->Lock2DSize(MF2DBuffer_LockFlags_Write, &scanline, &pitch, &start, &length));

	_reader.Render(scanline, pitch, format == MFVideoFormat_NV12 ? LcPixel::NV12 : LcPixel::RGB32, width, height);

	buffer2D->Unlock2D();
	return S_OK;
}
