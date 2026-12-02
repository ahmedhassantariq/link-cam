#include <windows.h>
#include <sddl.h>
#include <string.h>
#include "FrameReader.h"

#pragma comment(lib, "advapi32")

FrameReader::~FrameReader()
{
	CloseSection(_global);
	CloseSection(_local);
}

void FrameReader::CloseSection(Section& s)
{
	if (s.view)
	{
		UnmapViewOfFile(s.view);
		s.view = nullptr;
	}
	if (s.map)
	{
		CloseHandle(s.map);
		s.map = nullptr;
	}
}

bool FrameReader::OpenSection(Section& s, const wchar_t* name, bool allowCreate, bool* created)
{
	if (created) *created = false;
	HANDLE handle = nullptr;
	bool isNew = false;

	if (allowCreate)
	{
		// Everyone / SYSTEM / LOCAL SERVICE may read & write. The section contains only video frames.
		PSECURITY_DESCRIPTOR sd = nullptr;
		SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, FALSE };
		if (ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;WD)(A;;GA;;;SY)(A;;GA;;;LS)", SDDL_REVISION_1, &sd, nullptr))
		{
			sa.lpSecurityDescriptor = sd;
		}
		handle = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, LC_SHM_SIZE, name);
		if (handle)
		{
			isNew = GetLastError() != ERROR_ALREADY_EXISTS;
		}
		if (sd)
		{
			LocalFree(sd);
		}
	}

	if (!handle)
	{
		handle = OpenFileMappingW(FILE_MAP_READ, FALSE, name);
	}
	if (!handle)
		return false;

	auto view = (BYTE*)MapViewOfFile(handle, isNew ? FILE_MAP_ALL_ACCESS : FILE_MAP_READ, 0, 0, LC_SHM_SIZE);
	if (!view)
	{
		CloseHandle(handle);
		return false;
	}

	if (isNew)
	{
		auto hdr = (LcFrameHeader*)view;
		hdr->version = LC_FRAME_VERSION;
		hdr->magic = LC_FRAME_MAGIC;
	}

	s.map = handle;
	s.view = view;
	if (created) *created = isNew;
	return true;
}

void FrameReader::EnsureMappings()
{
	bool needGlobal = !_global.view;
	bool needLocal = _mode == Mode::DirectShow && !_local.view;
	if (!needGlobal && !needLocal)
		return;

	auto now = GetTickCount64();
	if (_lastAttempt && now - _lastAttempt < 1000)
		return;
	_lastAttempt = now;

	if (needLocal)
	{
		OpenSection(_local, LC_SHM_LOCAL_NAME, false, nullptr);
	}
	if (needGlobal)
	{
		// Only the Frame Server (LOCAL SERVICE) may create Global objects; elsewhere just try to open.
		OpenSection(_global, LC_SHM_NAME, _mode == Mode::MediaFoundation, nullptr);
	}
}

static INT64 FrameAge(const BYTE* section)
{
	auto hdr = (const LcFrameHeader*)section;
	if (hdr->magic != LC_FRAME_MAGIC || hdr->version != LC_FRAME_VERSION)
		return MAXINT64;
	auto age = (INT64)GetTickCount64() - (INT64)hdr->writerTick;
	return age < -1000 ? MAXINT64 : age;
}

const BYTE* FrameReader::FreshestFrame()
{
	const BYTE* best = nullptr;
	INT64 bestAge = 3000; // older than 3 s = LinkCam.exe closed or phone disconnected
	for (auto view : { _local.view, _global.view })
	{
		if (!view)
			continue;
		auto age = FrameAge(view);
		if (age <= bestAge)
		{
			best = view;
			bestAge = age;
		}
	}
	return best;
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

void FrameReader::BuildMaps(UINT sw, UINT ow)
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

bool FrameReader::CopyFrame(const BYTE* section, BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh)
{
	auto hdr = (const LcFrameHeader*)section;

	// Wait briefly if the writer is mid-copy; a rare torn frame is only cosmetic.
	for (int i = 0; i < 2000 && (hdr->seq & 1); i++)
	{
		YieldProcessor();
	}
	MemoryBarrier();

	UINT sw = hdr->width;
	UINT sh = hdr->height;
	if (!sw || !sh || sw > LC_MAX_WIDTH || sh > LC_MAX_HEIGHT || (sw & 1) || (sh & 1) || (UINT64)sw * sh * 3 / 2 > LC_DATA_CAPACITY)
		return false;

	const BYTE* srcY = section + LC_HEADER_SIZE;
	const BYTE* srcUV = srcY + (size_t)sw * sh;

	UINT ox, oy, ow, oh;
	FitRect(sw, sh, dw, dh, ox, oy, ow, oh);

	if (kind == LcPixel::NV12)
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

BYTE FrameReader::PlaceholderLuma(UINT x, UINT y, UINT dw, UINT dh) const
{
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
	bool inPhone = x >= px0 && x < px0 + phoneW && y >= py0 && y < py0 + phoneH;
	bool inInner = x >= px0 + border && x < px0 + phoneW - border && y >= py0 + border && y < py0 + phoneH - border;
	if (inPhone && !inInner)
		return 110;
	auto dx = (int)x - (int)dotCx;
	auto dy = (int)y - (int)dotCy;
	if (dx * dx + dy * dy <= (int)(dotR * dotR))
		return (BYTE)(60 + dotBright * 12);
	return 30;
}

bool FrameReader::RenderRows(const BYTE* section, BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh)
{
	UINT sw = 0, sh = 0, ox = 0, oy = 0, ow = dw, oh = dh;
	const BYTE* srcY = nullptr;
	const BYTE* srcUV = nullptr;
	if (section)
	{
		auto hdr = (const LcFrameHeader*)section;
		for (int i = 0; i < 2000 && (hdr->seq & 1); i++)
			YieldProcessor();
		MemoryBarrier();
		sw = hdr->width;
		sh = hdr->height;
		if (!sw || !sh || sw > LC_MAX_WIDTH || sh > LC_MAX_HEIGHT || (sw & 1) || (sh & 1) || (UINT64)sw * sh * 3 / 2 > LC_DATA_CAPACITY)
			return false;
		srcY = section + LC_HEADER_SIZE;
		srcUV = srcY + (size_t)sw * sh;
		FitRect(sw, sh, dw, dh, ox, oy, ow, oh);
		BuildMaps(sw, ow);
	}

	_rowY.resize(dw);
	_rowU.resize(dw / 2);
	_rowV.resize(dw / 2);
	auto rowY = _rowY.data();
	auto rowU = _rowU.data();
	auto rowV = _rowV.data();

	// I420 plane layout (only used for I420)
	auto chromaPitch = pitch / 2;
	auto planeU = dst + (INT64)pitch * dh;
	auto planeV = planeU + (INT64)chromaPitch * (dh / 2);

	for (UINT y = 0; y < dh; y++)
	{
		// 1. Build this row as Y + subsampled U/V.
		if (!section)
		{
			for (UINT x = 0; x < dw; x++)
				rowY[x] = PlaceholderLuma(x, y, dw, dh);
			memset(rowU, 128, dw / 2);
			memset(rowV, 128, dw / 2);
		}
		else if (y < oy || y >= oy + oh)
		{
			memset(rowY, 16, dw);
			memset(rowU, 128, dw / 2);
			memset(rowV, 128, dw / 2);
		}
		else
		{
			auto sy = (UINT)((UINT64)(y - oy) * sh / oh);
			auto sYrow = srcY + (size_t)sy * sw;
			auto sUVrow = srcUV + (size_t)(sy / 2) * sw;
			memset(rowY, 16, dw);
			memset(rowU, 128, dw / 2);
			memset(rowV, 128, dw / 2);
			for (UINT x = 0; x < ow; x++)
				rowY[ox + x] = sYrow[_xmap[x]];
			for (UINT x = 0; x < ow / 2; x++)
			{
				auto sx = _xmapUV[x];
				rowU[ox / 2 + x] = sUVrow[sx];
				rowV[ox / 2 + x] = sUVrow[sx + 1];
			}
		}

		// 2. Write it in the requested format.
		auto out = dst + (INT64)y * pitch;
		switch (kind)
		{
		case LcPixel::YUY2:
			for (UINT i = 0; i < dw / 2; i++)
			{
				out[4 * i] = rowY[2 * i];
				out[4 * i + 1] = rowU[i];
				out[4 * i + 2] = rowY[2 * i + 1];
				out[4 * i + 3] = rowV[i];
			}
			break;

		case LcPixel::I420:
			memcpy(out, rowY, dw);
			if ((y & 1) == 0)
			{
				memcpy(planeU + (INT64)(y / 2) * chromaPitch, rowU, dw / 2);
				memcpy(planeV + (INT64)(y / 2) * chromaPitch, rowV, dw / 2);
			}
			break;

		case LcPixel::RGB24:
			for (UINT x = 0; x < dw; x++)
			{
				int c = 298 * ((int)rowY[x] - 16);
				int u = (int)rowU[x / 2] - 128;
				int v = (int)rowV[x / 2] - 128;
				out[3 * x] = Clamp255((c + 516 * u + 128) >> 8);
				out[3 * x + 1] = Clamp255((c - 100 * u - 208 * v + 128) >> 8);
				out[3 * x + 2] = Clamp255((c + 409 * v + 128) >> 8);
			}
			break;

		default:
			return false;
		}
	}
	return true;
}

void FrameReader::FillPlaceholder(BYTE* dst, LONG pitch, LcPixel kind, UINT dw, UINT dh)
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

	if (kind == LcPixel::NV12)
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

bool FrameReader::Render(BYTE* dst, LONG pitch, LcPixel kind, UINT width, UINT height)
{
	_frameCount++;
	if (!dst || !width || !height)
		return false;

	EnsureMappings();
	auto section = FreshestFrame();

	if (kind == LcPixel::YUY2 || kind == LcPixel::I420 || kind == LcPixel::RGB24)
	{
		if (section && RenderRows(section, dst, pitch, kind, width, height))
			return true;
		RenderRows(nullptr, dst, pitch, kind, width, height);
		return false;
	}

	if (section && CopyFrame(section, dst, pitch, kind, width, height))
		return true;

	FillPlaceholder(dst, pitch, kind, width, height);
	return false;
}
