#include "pch.h"
#include <sddl.h>
#include "FrameSource.h"

#pragma comment(lib, "advapi32")

FrameSource::~FrameSource()
{
	if (_view)
	{
		UnmapViewOfFile(_view);
		_view = nullptr;
	}
	if (_map)
	{
		CloseHandle(_map);
		_map = nullptr;
	}
}

void FrameSource::EnsureMapping()
{
	if (_view)
		return;

	auto now = GetTickCount64();
	if (_lastAttempt && now - _lastAttempt < 1000)
		return;
	_lastAttempt = now;

	// Everyone / SYSTEM / LOCAL SERVICE may read & write. The section contains only video frames.
	PSECURITY_DESCRIPTOR sd = nullptr;
	SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, FALSE };
	if (ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;WD)(A;;GA;;;SY)(A;;GA;;;LS)", SDDL_REVISION_1, &sd, nullptr))
	{
		sa.lpSecurityDescriptor = sd;
	}

	bool created = false;
	auto handle = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, LC_SHM_SIZE, LC_SHM_NAME);
	if (handle)
	{
		created = GetLastError() != ERROR_ALREADY_EXISTS;
	}
	else
	{
		// No SeCreateGlobalPrivilege in this process (e.g. loaded in-proc by a client app): open it if it exists.
		handle = OpenFileMappingW(FILE_MAP_READ, FALSE, LC_SHM_NAME);
	}

	if (sd)
	{
		LocalFree(sd);
	}

	if (!handle)
		return;

	auto view = (BYTE*)MapViewOfFile(handle, created ? FILE_MAP_ALL_ACCESS : FILE_MAP_READ, 0, 0, LC_SHM_SIZE);
	if (!view)
	{
		CloseHandle(handle);
		return;
	}

	if (created)
	{
		auto hdr = (LcFrameHeader*)view;
		hdr->version = LC_FRAME_VERSION;
		hdr->magic = LC_FRAME_MAGIC;
	}

	WINTRACE(L"FrameSource mapped shared memory (created:%d)", created ? 1 : 0);
	_map = handle;
	_view = view;
}

static void FitRect(UINT sw, UINT sh, UINT dw, UINT dh, UINT& ox, UINT& oy, UINT& ow, UINT& oh)
{
	if ((UINT64)sw * dh > (UINT64)sh * dw)
	{
		ow = dw;
		oh = (UINT)((UINT64)sh * dw / sw);
	}
	else
	{
		oh = dh;
		ow = (UINT)((UINT64)sw * dh / sh);
	}
	ow &= ~1u;
	oh &= ~1u;
	if (ow < 2) ow = 2;
	if (oh < 2) oh = 2;
	ox = ((dw - ow) / 2) & ~1u;
	oy = ((dh - oh) / 2) & ~1u;
}

void FrameSource::BuildMaps(UINT sw, UINT ow)
{
	if (_mapSw == sw && _mapOw == ow && _xmap.size() == ow)
		return;

	_xmap.resize(ow);
	for (UINT x = 0; x < ow; x++)
	{
		_xmap[x] = (UINT)((UINT64)x * sw / ow);
	}

	auto ow2 = ow / 2;
	auto sw2 = sw / 2;
	_xmapUV.resize(ow2);
	for (UINT x = 0; x < ow2; x++)
	{
		_xmapUV[x] = (UINT)((UINT64)x * sw2 / ow2) * 2;
	}
	_mapSw = sw;
	_mapOw = ow;
}

static inline BYTE Clamp255(int v)
{
	return (BYTE)(v < 0 ? 0 : (v > 255 ? 255 : v));
}

bool FrameSource::CopyFrame(BYTE* dst, LONG pitch, REFGUID format, UINT dw, UINT dh)
{
	if (!_view)
		return false;

	auto hdr = (const LcFrameHeader*)_view;
	if (hdr->magic != LC_FRAME_MAGIC || hdr->version != LC_FRAME_VERSION)
		return false;

	// Wait briefly if the writer is mid-copy; a rare torn frame is only cosmetic.
	for (int i = 0; i < 2000 && (hdr->seq & 1); i++)
	{
		YieldProcessor();
	}
	MemoryBarrier();

	auto age = (INT64)GetTickCount64() - (INT64)hdr->writerTick;
	if (age > 3000 || age < -1000)
		return false; // LinkCam.exe not running or no phone connected

	UINT sw = hdr->width;
	UINT sh = hdr->height;
	if (!sw || !sh || sw > LC_MAX_WIDTH || sh > LC_MAX_HEIGHT || (sw & 1) || (sh & 1) || (UINT64)sw * sh * 3 / 2 > LC_DATA_CAPACITY)
		return false;

	const BYTE* srcY = _view + LC_HEADER_SIZE;
	const BYTE* srcUV = srcY + (size_t)sw * sh;

	UINT ox, oy, ow, oh;
	FitRect(sw, sh, dw, dh, ox, oy, ow, oh);

	if (format == MFVideoFormat_NV12)
	{
		BYTE* dstUV = dst + (INT64)pitch * dh;
		if (sw == dw && sh == dh)
		{
			for (UINT y = 0; y < dh; y++)
				memcpy(dst + (INT64)y * pitch, srcY + (size_t)y * sw, dw);
			for (UINT y = 0; y < dh / 2; y++)
				memcpy(dstUV + (INT64)y * pitch, srcUV + (size_t)y * sw, dw);
			return true;
		}

		// black bars
		if (ow != dw || oh != dh)
		{
			for (UINT y = 0; y < dh; y++)
				memset(dst + (INT64)y * pitch, 16, dw);
			for (UINT y = 0; y < dh / 2; y++)
				memset(dstUV + (INT64)y * pitch, 128, dw);
		}

		BuildMaps(sw, ow);
		for (UINT y = 0; y < oh; y++)
		{
			auto sy = (UINT)((UINT64)y * sh / oh);
			auto s = srcY + (size_t)sy * sw;
			auto d = dst + (INT64)(oy + y) * pitch + ox;
			for (UINT x = 0; x < ow; x++)
				d[x] = s[_xmap[x]];
		}

		auto oh2 = oh / 2;
		auto sh2 = sh / 2;
		for (UINT y = 0; y < oh2; y++)
		{
			auto sy = (UINT)((UINT64)y * sh2 / oh2);
			auto s = srcUV + (size_t)sy * sw;
			auto d = dstUV + (INT64)(oy / 2 + y) * pitch + ox;
			for (UINT x = 0; x < ow / 2; x++)
			{
				auto sx = _xmapUV[x];
				d[2 * x] = s[sx];
				d[2 * x + 1] = s[sx + 1];
			}
		}
		return true;
	}

	// RGB32 (BGRX in memory), BT.601 limited range
	BuildMaps(sw, ow);
	for (UINT y = 0; y < dh; y++)
	{
		auto row = (UINT32*)(dst + (INT64)y * pitch);
		if (y < oy || y >= oy + oh)
		{
			for (UINT x = 0; x < dw; x++)
				row[x] = 0xFF000000;
			continue;
		}

		auto sy = (UINT)((UINT64)(y - oy) * sh / oh);
		auto sY = srcY + (size_t)sy * sw;
		auto sUV = srcUV + (size_t)(sy / 2) * sw;
		for (UINT x = 0; x < dw; x++)
		{
			if (x < ox || x >= ox + ow)
			{
				row[x] = 0xFF000000;
				continue;
			}
			auto sx = _xmap[x - ox];
			int c = 298 * ((int)sY[sx] - 16);
			auto uvx = sx & ~1u;
			int u = (int)sUV[uvx] - 128;
			int v = (int)sUV[uvx + 1] - 128;
			auto r = Clamp255((c + 409 * v + 128) >> 8);
			auto g = Clamp255((c - 100 * u - 208 * v + 128) >> 8);
			auto b = Clamp255((c + 516 * u + 128) >> 8);
			row[x] = 0xFF000000 | ((UINT32)r << 16) | ((UINT32)g << 8) | b;
		}
	}
	return true;
}

void FrameSource::FillPlaceholder(BYTE* dst, LONG pitch, REFGUID format, UINT dw, UINT dh)
{
	// Dark background with a phone outline and a slowly pulsing dot: "waiting for iPhone".
	auto phoneH = dh / 3;
	auto phoneW = phoneH / 2;
	auto px0 = (dw - phoneW) / 2;
	auto py0 = (dh - phoneH) / 2;
	auto border = dh / 120 + 2;
	auto pulse = (int)((_frameCount / 3) % 20);
	auto dotBright = pulse < 10 ? pulse : 20 - pulse;
	auto dotR = dh / 60 + 2;
	auto dotCx = dw / 2;
	auto dotCy = py0 + phoneH + dh / 12;

	auto lumaAt = [&](UINT x, UINT y) -> BYTE
	{
		bool inPhone = x >= px0 && x < px0 + phoneW && y >= py0 && y < py0 + phoneH;
		bool inInner = x >= px0 + border && x < px0 + phoneW - border && y >= py0 + border && y < py0 + phoneH - border;
		if (inPhone && !inInner)
			return 110;
		auto dx = (int)x - (int)dotCx;
		auto dy = (int)y - (int)dotCy;
		if (dx * dx + dy * dy <= (int)(dotR * dotR))
			return (BYTE)(60 + dotBright * 12);
		return 30;
	};

	if (format == MFVideoFormat_NV12)
	{
		for (UINT y = 0; y < dh; y++)
		{
			auto row = dst + (INT64)y * pitch;
			for (UINT x = 0; x < dw; x++)
				row[x] = lumaAt(x, y);
		}
		auto dstUV = dst + (INT64)pitch * dh;
		for (UINT y = 0; y < dh / 2; y++)
			memset(dstUV + (INT64)y * pitch, 128, dw);
		return;
	}

	for (UINT y = 0; y < dh; y++)
	{
		auto row = (UINT32*)(dst + (INT64)y * pitch);
		for (UINT x = 0; x < dw; x++)
		{
			auto l = (UINT32)lumaAt(x, y);
			row[x] = 0xFF000000 | (l << 16) | (l << 8) | l;
		}
	}
}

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

	EnsureMapping();
	if (!CopyFrame(scanline, pitch, format, width, height))
	{
		FillPlaceholder(scanline, pitch, format, width, height);
	}

	buffer2D->Unlock2D();
	_frameCount++;
	return S_OK;
}
