// LinkCam DirectShow virtual camera for Windows 10 (and any app that only uses DirectShow).
// Registered in the "Video Capture Sources" category, so Zoom, Teams, Skype, Chrome/Edge (Meet), OBS...
// list it as a webcam named "LinkCam". The filter runs inside the camera app and reads frames that
// LinkCam.exe publishes in shared memory (see shared/LcShared.h).
//
// Built on the Microsoft DirectShow base classes (third_party/baseclasses, MIT).

#include <streams.h>
#include <initguid.h>
#include <dvdmedia.h>
#include "FrameReader.h"

#pragma comment(lib, "strmiids")
#pragma comment(lib, "winmm")

// {2D259D2A-AF81-4B3E-AEF8-9D7A1FE37254}
DEFINE_GUID(CLSID_LinkCamDShow, 0x2d259d2a, 0xaf81, 0x4b3e, 0xae, 0xf8, 0x9d, 0x7a, 0x1f, 0xe3, 0x72, 0x54);

// FOURCC-based subtypes (not all are declared in older SDK headers).
DEFINE_GUID(LC_MEDIASUBTYPE_I420, 0x30323449, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
DEFINE_GUID(LC_MEDIASUBTYPE_YUY2, 0x32595559, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
DEFINE_GUID(LC_MEDIASUBTYPE_NV12, 0x3231564E, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

namespace
{
	struct Format
	{
		LcPixel kind;
		LONG width;
		LONG height;
	};

	// The first entry is the default. YUY2 and I420 are what every DirectShow consumer understands
	// (Firefox/WebRTC, Chrome, Zoom, Skype, OBS); NV12 and RGB are offered for apps that prefer them.
	const Format kFormats[] =
	{
		{ LcPixel::YUY2, 1280, 720 },
		{ LcPixel::YUY2, 1920, 1080 },
		{ LcPixel::YUY2, 640, 360 },
		{ LcPixel::I420, 1280, 720 },
		{ LcPixel::I420, 1920, 1080 },
		{ LcPixel::I420, 640, 360 },
		{ LcPixel::NV12, 1280, 720 },
		{ LcPixel::NV12, 1920, 1080 },
		{ LcPixel::RGB24, 1280, 720 },
		{ LcPixel::RGB24, 640, 360 },
		{ LcPixel::RGB32, 1280, 720 },
	};
	const int kFormatCount = sizeof(kFormats) / sizeof(kFormats[0]);
	const REFERENCE_TIME kFrameTime = 333333; // 30 fps

	WORD BitCount(LcPixel k)
	{
		switch (k)
		{
		case LcPixel::YUY2: return 16;
		case LcPixel::RGB24: return 24;
		case LcPixel::RGB32: return 32;
		default: return 12; // NV12, I420
		}
	}

	DWORD Compression(LcPixel k)
	{
		switch (k)
		{
		case LcPixel::YUY2: return MAKEFOURCC('Y', 'U', 'Y', '2');
		case LcPixel::I420: return MAKEFOURCC('I', '4', '2', '0');
		case LcPixel::NV12: return MAKEFOURCC('N', 'V', '1', '2');
		default: return BI_RGB;
		}
	}

	const GUID& Subtype(LcPixel k)
	{
		switch (k)
		{
		case LcPixel::YUY2: return LC_MEDIASUBTYPE_YUY2;
		case LcPixel::I420: return LC_MEDIASUBTYPE_I420;
		case LcPixel::NV12: return LC_MEDIASUBTYPE_NV12;
		case LcPixel::RGB24: return MEDIASUBTYPE_RGB24;
		default: return MEDIASUBTYPE_RGB32;
		}
	}

	DWORD ImageSize(const Format& f)
	{
		return (DWORD)((UINT64)f.width * f.height * BitCount(f.kind) / 8);
	}
}

class CLinkCamFilter;

class CLinkCamStream : public CSourceStream, public IAMStreamConfig, public IKsPropertySet
{
public:
	CLinkCamStream(HRESULT* phr, CLinkCamFilter* parent, LPCWSTR pinName);

	// IUnknown: one implementation for IPin, IAMStreamConfig and IKsPropertySet (ref counts go to the filter).
	DECLARE_IUNKNOWN;
	STDMETHODIMP NonDelegatingQueryInterface(REFIID riid, void** ppv) override;

	// IQualityControl
	STDMETHODIMP Notify(IBaseFilter*, Quality) override { return E_NOTIMPL; }

	// IAMStreamConfig
	HRESULT STDMETHODCALLTYPE SetFormat(AM_MEDIA_TYPE* pmt) override;
	HRESULT STDMETHODCALLTYPE GetFormat(AM_MEDIA_TYPE** ppmt) override;
	HRESULT STDMETHODCALLTYPE GetNumberOfCapabilities(int* piCount, int* piSize) override;
	HRESULT STDMETHODCALLTYPE GetStreamCaps(int iIndex, AM_MEDIA_TYPE** ppmt, BYTE* pSCC) override;

	// IKsPropertySet
	HRESULT STDMETHODCALLTYPE Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD) override;
	HRESULT STDMETHODCALLTYPE Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID pInstanceData, DWORD cbInstanceData,
		LPVOID pPropData, DWORD cbPropData, DWORD* pcbReturned) override;
	HRESULT STDMETHODCALLTYPE QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD* pTypeSupport) override;

	// CSourceStream
	HRESULT FillBuffer(IMediaSample* pms) override;
	HRESULT DecideBufferSize(IMemAllocator* pAlloc, ALLOCATOR_PROPERTIES* pProperties) override;
	HRESULT CheckMediaType(const CMediaType* pMediaType) override;
	HRESULT GetMediaType(int iPosition, CMediaType* pmt) override;
	HRESULT SetMediaType(const CMediaType* pmt) override;
	HRESULT OnThreadCreate() override;

private:
	static int FindFormat(const CMediaType* pmt);

	CLinkCamFilter* m_parent;
	FrameReader m_reader{ FrameReader::Mode::DirectShow };
	REFERENCE_TIME m_rtNext = 0;
	LONGLONG m_startQpc = 0;
	LONGLONG m_qpcFrequency = 1;
	LONGLONG m_frameIndex = 0;
	int m_formatIndex = 0;
};

class CLinkCamFilter : public CSource
{
public:
	static CUnknown* WINAPI CreateInstance(LPUNKNOWN lpunk, HRESULT* phr);
	STDMETHODIMP NonDelegatingQueryInterface(REFIID riid, void** ppv) override;
	IFilterGraph* Graph() { return m_pGraph; }

private:
	CLinkCamFilter(LPUNKNOWN lpunk, HRESULT* phr);
};

// ---------------------------------------------------------------- filter

CLinkCamFilter::CLinkCamFilter(LPUNKNOWN lpunk, HRESULT* phr)
	: CSource(NAME("LinkCam"), lpunk, CLSID_LinkCamDShow)
{
	// CSourceStream's constructor registers itself with this filter (AddPin), which owns it.
	new CLinkCamStream(phr, this, L"Capture");
}

CUnknown* WINAPI CLinkCamFilter::CreateInstance(LPUNKNOWN lpunk, HRESULT* phr)
{
	ASSERT(phr);
	CUnknown* punk = new CLinkCamFilter(lpunk, phr);
	if (!punk && phr)
		*phr = E_OUTOFMEMORY;
	return punk;
}

STDMETHODIMP CLinkCamFilter::NonDelegatingQueryInterface(REFIID riid, void** ppv)
{
	// Apps often ask the filter (not the pin) for these.
	if ((riid == IID_IAMStreamConfig || riid == IID_IKsPropertySet) && m_iPins > 0 && m_paStreams[0])
		return m_paStreams[0]->QueryInterface(riid, ppv);
	return CSource::NonDelegatingQueryInterface(riid, ppv);
}

// ---------------------------------------------------------------- pin

CLinkCamStream::CLinkCamStream(HRESULT* phr, CLinkCamFilter* parent, LPCWSTR pinName)
	: CSourceStream(NAME("LinkCam"), phr, parent, pinName), m_parent(parent)
{
	CMediaType mt;
	GetMediaType(0, &mt);
	CSourceStream::SetMediaType(&mt);
}

STDMETHODIMP CLinkCamStream::NonDelegatingQueryInterface(REFIID riid, void** ppv)
{
	CheckPointer(ppv, E_POINTER);
	if (riid == IID_IAMStreamConfig)
		return GetInterface(static_cast<IAMStreamConfig*>(this), ppv);
	if (riid == IID_IKsPropertySet)
		return GetInterface(static_cast<IKsPropertySet*>(this), ppv);
	return CSourceStream::NonDelegatingQueryInterface(riid, ppv);
}

HRESULT CLinkCamStream::GetMediaType(int iPosition, CMediaType* pmt)
{
	CheckPointer(pmt, E_POINTER);
	if (iPosition < 0)
		return E_INVALIDARG;
	if (iPosition >= kFormatCount)
		return VFW_S_NO_MORE_ITEMS;

	const auto& f = kFormats[iPosition];
	auto pvi = (VIDEOINFOHEADER*)pmt->AllocFormatBuffer(sizeof(VIDEOINFOHEADER));
	if (!pvi)
		return E_OUTOFMEMORY;
	ZeroMemory(pvi, sizeof(VIDEOINFOHEADER));

	pvi->bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
	pvi->bmiHeader.biWidth = f.width;
	pvi->bmiHeader.biHeight = f.height; // RGB: positive = bottom-up; YUV is always top-down
	pvi->bmiHeader.biPlanes = 1;
	pvi->bmiHeader.biBitCount = BitCount(f.kind);
	pvi->bmiHeader.biCompression = Compression(f.kind);
	pvi->bmiHeader.biSizeImage = ImageSize(f);
	pvi->AvgTimePerFrame = kFrameTime;
	pvi->dwBitRate = (DWORD)((UINT64)ImageSize(f) * 8 * 30);

	pmt->SetType(&MEDIATYPE_Video);
	pmt->SetFormatType(&FORMAT_VideoInfo);
	pmt->SetTemporalCompression(FALSE);
	pmt->SetSubtype(&Subtype(f.kind));
	pmt->SetSampleSize(pvi->bmiHeader.biSizeImage);
	return NOERROR;
}

int CLinkCamStream::FindFormat(const CMediaType* pmt)
{
	if (!pmt || *pmt->Type() != MEDIATYPE_Video || *pmt->FormatType() != FORMAT_VideoInfo || !pmt->Format()
		|| pmt->FormatLength() < sizeof(VIDEOINFOHEADER))
		return -1;

	auto pvi = (const VIDEOINFOHEADER*)pmt->Format();
	for (int i = 0; i < kFormatCount; i++)
	{
		const auto& f = kFormats[i];
		if (*pmt->Subtype() == Subtype(f.kind) && f.width == pvi->bmiHeader.biWidth && f.height == abs(pvi->bmiHeader.biHeight))
			return i;
	}
	return -1;
}

HRESULT CLinkCamStream::CheckMediaType(const CMediaType* pMediaType)
{
	return FindFormat(pMediaType) >= 0 ? S_OK : E_FAIL;
}

HRESULT CLinkCamStream::SetMediaType(const CMediaType* pmt)
{
	auto index = FindFormat(pmt);
	if (index < 0)
		return E_FAIL;
	auto hr = CSourceStream::SetMediaType(pmt);
	if (SUCCEEDED(hr))
		m_formatIndex = index;
	return hr;
}

HRESULT CLinkCamStream::DecideBufferSize(IMemAllocator* pAlloc, ALLOCATOR_PROPERTIES* pProperties)
{
	CheckPointer(pAlloc, E_POINTER);
	CheckPointer(pProperties, E_POINTER);
	CAutoLock lock(m_pFilter->pStateLock());

	auto pvi = (VIDEOINFOHEADER*)m_mt.Format();
	pProperties->cBuffers = 1;
	pProperties->cbBuffer = pvi->bmiHeader.biSizeImage;

	ALLOCATOR_PROPERTIES actual;
	auto hr = pAlloc->SetProperties(pProperties, &actual);
	if (FAILED(hr))
		return hr;
	return actual.cbBuffer < pProperties->cbBuffer ? E_FAIL : NOERROR;
}

HRESULT CLinkCamStream::OnThreadCreate()
{
	LARGE_INTEGER qpc, freq;
	QueryPerformanceCounter(&qpc);
	QueryPerformanceFrequency(&freq);
	m_startQpc = qpc.QuadPart;
	m_qpcFrequency = freq.QuadPart ? freq.QuadPart : 1;
	m_frameIndex = 0;
	m_rtNext = 0;
	return NOERROR;
}

HRESULT CLinkCamStream::FillBuffer(IMediaSample* pms)
{
	CheckPointer(pms, E_POINTER);

	// Pace at 30 fps on the wall clock (a live source must not run as fast as the CPU allows).
	LARGE_INTEGER qpc;
	QueryPerformanceCounter(&qpc);
	auto elapsed100ns = (qpc.QuadPart - m_startQpc) * 10000000 / m_qpcFrequency;
	auto due = m_frameIndex * kFrameTime;
	if (due > elapsed100ns)
	{
		Sleep((DWORD)((due - elapsed100ns) / 10000));
	}
	else if (elapsed100ns - due > kFrameTime * 5)
	{
		m_frameIndex = elapsed100ns / kFrameTime; // fell behind (app paused us): don't burst
	}
	m_frameIndex++;

	REFERENCE_TIME start = m_rtNext;
	m_rtNext += kFrameTime;
	pms->SetTime(&start, &m_rtNext);
	pms->SetSyncPoint(TRUE);
	pms->SetDiscontinuity(start == 0);

	BYTE* data = nullptr;
	auto hr = pms->GetPointer(&data);
	if (FAILED(hr))
		return hr;

	const auto& f = kFormats[m_formatIndex];
	if ((DWORD)pms->GetSize() < ImageSize(f))
		return E_FAIL;

	switch (f.kind)
	{
	case LcPixel::YUY2:
		m_reader.Render(data, f.width * 2, f.kind, f.width, f.height);
		break;
	case LcPixel::NV12:
	case LcPixel::I420:
		m_reader.Render(data, f.width, f.kind, f.width, f.height);
		break;
	default:
	{
		// RGB DIBs with positive height are bottom-up: start at the last row and walk upwards.
		LONG stride = ((f.width * BitCount(f.kind) / 8) + 3) & ~3;
		m_reader.Render(data + (size_t)(f.height - 1) * stride, -stride, f.kind, f.width, f.height);
		break;
	}
	}
	pms->SetActualDataLength(ImageSize(f));
	return NOERROR;
}

// IAMStreamConfig

HRESULT STDMETHODCALLTYPE CLinkCamStream::SetFormat(AM_MEDIA_TYPE* pmt)
{
	CheckPointer(pmt, E_POINTER);
	CAutoLock lock(m_pFilter->pStateLock());
	CMediaType mt(*pmt);
	if (FindFormat(&mt) < 0)
		return VFW_E_INVALIDMEDIATYPE;

	auto hr = SetMediaType(&mt);
	if (FAILED(hr))
		return hr;

	IPin* connected = nullptr;
	if (SUCCEEDED(ConnectedTo(&connected)) && connected)
	{
		if (auto graph = m_parent->Graph())
			graph->Reconnect(this);
		connected->Release();
	}
	return S_OK;
}

HRESULT STDMETHODCALLTYPE CLinkCamStream::GetFormat(AM_MEDIA_TYPE** ppmt)
{
	CheckPointer(ppmt, E_POINTER);
	*ppmt = CreateMediaType(&m_mt);
	return *ppmt ? S_OK : E_OUTOFMEMORY;
}

HRESULT STDMETHODCALLTYPE CLinkCamStream::GetNumberOfCapabilities(int* piCount, int* piSize)
{
	CheckPointer(piCount, E_POINTER);
	CheckPointer(piSize, E_POINTER);
	*piCount = kFormatCount;
	*piSize = sizeof(VIDEO_STREAM_CONFIG_CAPS);
	return S_OK;
}

HRESULT STDMETHODCALLTYPE CLinkCamStream::GetStreamCaps(int iIndex, AM_MEDIA_TYPE** ppmt, BYTE* pSCC)
{
	CheckPointer(ppmt, E_POINTER);
	CheckPointer(pSCC, E_POINTER);
	if (iIndex < 0 || iIndex >= kFormatCount)
		return E_INVALIDARG;

	CMediaType mt;
	auto hr = GetMediaType(iIndex, &mt);
	if (FAILED(hr))
		return hr;
	*ppmt = CreateMediaType(&mt);
	if (!*ppmt)
		return E_OUTOFMEMORY;

	const auto& f = kFormats[iIndex];
	auto caps = (VIDEO_STREAM_CONFIG_CAPS*)pSCC;
	ZeroMemory(caps, sizeof(VIDEO_STREAM_CONFIG_CAPS));
	caps->guid = FORMAT_VideoInfo;
	caps->VideoStandard = AnalogVideo_None;
	caps->InputSize.cx = caps->MinCroppingSize.cx = caps->MaxCroppingSize.cx = f.width;
	caps->InputSize.cy = caps->MinCroppingSize.cy = caps->MaxCroppingSize.cy = f.height;
	caps->CropGranularityX = caps->CropGranularityY = 1;
	caps->CropAlignX = caps->CropAlignY = 1;
	caps->MinOutputSize.cx = caps->MaxOutputSize.cx = f.width;
	caps->MinOutputSize.cy = caps->MaxOutputSize.cy = f.height;
	caps->OutputGranularityX = caps->OutputGranularityY = 1;
	caps->MinFrameInterval = caps->MaxFrameInterval = kFrameTime;
	caps->MinBitsPerSecond = caps->MaxBitsPerSecond = (LONG)((UINT64)ImageSize(f) * 8 * 30);
	return S_OK;
}

// IKsPropertySet: identifies the pin as a capture pin.

HRESULT STDMETHODCALLTYPE CLinkCamStream::Set(REFGUID, DWORD, LPVOID, DWORD, LPVOID, DWORD)
{
	return E_NOTIMPL;
}

HRESULT STDMETHODCALLTYPE CLinkCamStream::Get(REFGUID guidPropSet, DWORD dwPropID, LPVOID, DWORD,
	LPVOID pPropData, DWORD cbPropData, DWORD* pcbReturned)
{
	if (guidPropSet != AMPROPSETID_Pin)
		return E_PROP_SET_UNSUPPORTED;
	if (dwPropID != AMPROPERTY_PIN_CATEGORY)
		return E_PROP_ID_UNSUPPORTED;
	if (!pPropData && !pcbReturned)
		return E_POINTER;
	if (pcbReturned)
		*pcbReturned = sizeof(GUID);
	if (!pPropData)
		return S_OK;
	if (cbPropData < sizeof(GUID))
		return E_UNEXPECTED;
	*(GUID*)pPropData = PIN_CATEGORY_CAPTURE;
	return S_OK;
}

HRESULT STDMETHODCALLTYPE CLinkCamStream::QuerySupported(REFGUID guidPropSet, DWORD dwPropID, DWORD* pTypeSupport)
{
	if (guidPropSet != AMPROPSETID_Pin)
		return E_PROP_SET_UNSUPPORTED;
	if (dwPropID != AMPROPERTY_PIN_CATEGORY)
		return E_PROP_ID_UNSUPPORTED;
	if (pTypeSupport)
		*pTypeSupport = KSPROPERTY_SUPPORT_GET;
	return S_OK;
}

// ---------------------------------------------------------------- registration

namespace
{
	const AMOVIESETUP_MEDIATYPE kPinTypes = { &MEDIATYPE_Video, &MEDIASUBTYPE_NULL };
	const AMOVIESETUP_PIN kPin = { const_cast<LPWSTR>(L"Capture"), FALSE, TRUE, FALSE, FALSE, &CLSID_NULL, nullptr, 1, &kPinTypes };
	const AMOVIESETUP_FILTER kFilter = { &CLSID_LinkCamDShow, L"LinkCam", MERIT_DO_NOT_USE, 1, &kPin };
}

CFactoryTemplate g_Templates[] =
{
	{ L"LinkCam", &CLSID_LinkCamDShow, CLinkCamFilter::CreateInstance, nullptr, &kFilter },
};
int g_cTemplates = sizeof(g_Templates) / sizeof(g_Templates[0]);

// Defined in baseclasses/dllsetup.cpp but not declared in its header.
STDAPI AMovieSetupRegisterServer(CLSID clsServer, LPCWSTR szDescription, LPCWSTR szFileName,
	LPCWSTR szThreadingModel, LPCWSTR szServerType);
STDAPI AMovieSetupUnregisterServer(CLSID clsServer);

static HRESULT RegisterFilter(BOOL registerIt)
{
	WCHAR fileName[MAX_PATH];
	if (!GetModuleFileNameW(g_hInst, fileName, MAX_PATH))
		return AmHresultFromWin32(GetLastError());

	auto hrInit = CoInitialize(nullptr);
	HRESULT hr = S_OK;
	if (registerIt)
		hr = AMovieSetupRegisterServer(CLSID_LinkCamDShow, L"LinkCam", fileName, L"Both", L"InprocServer32");

	if (SUCCEEDED(hr))
	{
		IFilterMapper2* mapper = nullptr;
		hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER, IID_IFilterMapper2, (void**)&mapper);
		if (SUCCEEDED(hr))
		{
			if (registerIt)
			{
				IMoniker* moniker = nullptr;
				REGFILTER2 rf2{};
				rf2.dwVersion = 1;
				rf2.dwMerit = MERIT_DO_NOT_USE;
				rf2.cPins = 1;
				rf2.rgPins = &kPin;
				hr = mapper->RegisterFilter(CLSID_LinkCamDShow, L"LinkCam", &moniker, &CLSID_VideoInputDeviceCategory, nullptr, &rf2);
				if (moniker)
					moniker->Release();
			}
			else
			{
				hr = mapper->UnregisterFilter(&CLSID_VideoInputDeviceCategory, nullptr, CLSID_LinkCamDShow);
			}
			mapper->Release();
		}
	}

	if (SUCCEEDED(hr) && !registerIt)
		hr = AMovieSetupUnregisterServer(CLSID_LinkCamDShow);

	if (SUCCEEDED(hrInit))
		CoUninitialize();
	return hr;
}

STDAPI DllRegisterServer()
{
	return RegisterFilter(TRUE);
}

STDAPI DllUnregisterServer()
{
	return RegisterFilter(FALSE);
}

extern "C" BOOL WINAPI DllEntryPoint(HINSTANCE, ULONG, LPVOID);

BOOL APIENTRY DllMain(HMODULE hModule, DWORD dwReason, LPVOID lpReserved)
{
	return DllEntryPoint((HINSTANCE)hModule, dwReason, lpReserved);
}
