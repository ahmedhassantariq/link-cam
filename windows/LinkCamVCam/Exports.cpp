#include "pch.h"
#include "Tools.h"

// Flat C API used by LinkCam.exe (P/Invoke). Two parts:
//  1. lc_decoder_*: H.264 -> NV12 using the Media Foundation H.264 decoder MFT (built into Windows).
//  2. lc_vcam_*:    create / remove the virtual camera with MFCreateVirtualCamera (Windows 11).

namespace
{
	struct DecodedFrame
	{
		std::vector<BYTE> data;
		UINT32 width = 0;
		UINT32 height = 0;
		INT64 timestamp = 0;
	};

	class H264Decoder
	{
	public:
		~H264Decoder()
		{
			_mft.reset();
			if (_mfStarted)
			{
				MFShutdown();
			}
		}

		HRESULT Initialize()
		{
			RETURN_IF_FAILED(MFStartup(MF_VERSION, MFSTARTUP_LITE));
			_mfStarted = true;

			RETURN_IF_FAILED(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&_mft)));

			wil::com_ptr_nothrow<IMFAttributes> attributes;
			if (SUCCEEDED(_mft->GetAttributes(&attributes)))
			{
				// Output each frame as soon as it's decoded (no reordering delay).
				attributes->SetUINT32(MF_LOW_LATENCY, TRUE);
			}

			wil::com_ptr_nothrow<IMFMediaType> inputType;
			RETURN_IF_FAILED(MFCreateMediaType(&inputType));
			RETURN_IF_FAILED(inputType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
			RETURN_IF_FAILED(inputType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
			RETURN_IF_FAILED(inputType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
			RETURN_IF_FAILED(_mft->SetInputType(0, inputType.get(), 0));

			// May fail until the first SPS is seen; MF_E_TRANSFORM_STREAM_CHANGE will retry.
			SetOutputNV12();

			_mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
			_mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
			return S_OK;
		}

		HRESULT Decode(const BYTE* data, DWORD length, INT64 timestamp)
		{
			RETURN_HR_IF_NULL(E_POINTER, data);
			RETURN_HR_IF(E_INVALIDARG, !length);

			wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
			RETURN_IF_FAILED(MFCreateMemoryBuffer(length, &buffer));
			BYTE* dst = nullptr;
			RETURN_IF_FAILED(buffer->Lock(&dst, nullptr, nullptr));
			memcpy(dst, data, length);
			buffer->Unlock();
			RETURN_IF_FAILED(buffer->SetCurrentLength(length));

			wil::com_ptr_nothrow<IMFSample> sample;
			RETURN_IF_FAILED(MFCreateSample(&sample));
			RETURN_IF_FAILED(sample->AddBuffer(buffer.get()));
			sample->SetSampleTime(timestamp);
			sample->SetSampleDuration(333333);

			auto hr = _mft->ProcessInput(0, sample.get(), 0);
			if (hr == MF_E_NOTACCEPTING)
			{
				RETURN_IF_FAILED(Drain());
				hr = _mft->ProcessInput(0, sample.get(), 0);
			}
			RETURN_IF_FAILED(hr);
			return Drain();
		}

		int Receive(BYTE* dst, int capacity, int* width, int* height, INT64* timestamp)
		{
			std::lock_guard<std::mutex> lock(_lock);
			if (_frames.empty())
				return 0;

			auto& f = _frames.front();
			if (width) *width = (int)f.width;
			if (height) *height = (int)f.height;
			if (timestamp) *timestamp = f.timestamp;
			if (!dst || capacity < (int)f.data.size())
				return -2; // caller must grow its buffer

			memcpy(dst, f.data.data(), f.data.size());
			_frames.pop_front();
			return 1;
		}

		void Flush()
		{
			_mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
			std::lock_guard<std::mutex> lock(_lock);
			_frames.clear();
		}

	private:
		HRESULT SetOutputNV12()
		{
			for (DWORD i = 0;; i++)
			{
				wil::com_ptr_nothrow<IMFMediaType> type;
				auto hr = _mft->GetOutputAvailableType(0, i, &type);
				if (hr == MF_E_NO_MORE_TYPES)
					return MF_E_INVALIDMEDIATYPE;
				if (FAILED(hr))
					return hr;

				GUID subtype{};
				if (FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) || subtype != MFVideoFormat_NV12)
					continue;

				RETURN_IF_FAILED(_mft->SetOutputType(0, type.get(), 0));

				UINT32 w = 0, h = 0;
				MFGetAttributeSize(type.get(), MF_MT_FRAME_SIZE, &w, &h);
				_codedWidth = w;
				_codedHeight = h;

				MFVideoArea area{};
				if (SUCCEEDED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, (UINT8*)&area, sizeof(area), nullptr)) && area.Area.cx > 0 && area.Area.cy > 0)
				{
					_visibleWidth = (UINT32)area.Area.cx;
					_visibleHeight = (UINT32)area.Area.cy;
				}
				else
				{
					_visibleWidth = w;
					_visibleHeight = h;
				}

				UINT32 stride = 0;
				_stride = SUCCEEDED(type->GetUINT32(MF_MT_DEFAULT_STRIDE, &stride)) && stride ? (UINT32)abs((INT32)stride) : w;
				return S_OK;
			}
		}

		HRESULT Drain()
		{
			for (;;)
			{
				MFT_OUTPUT_STREAM_INFO info{};
				RETURN_IF_FAILED(_mft->GetOutputStreamInfo(0, &info));
				auto mftProvides = (info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;

				wil::com_ptr_nothrow<IMFSample> ownSample;
				if (!mftProvides)
				{
					wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
					auto size = info.cbSize ? info.cbSize : (_codedWidth * _codedHeight * 3 / 2);
					if (!size)
						size = 1920 * 1088 * 3 / 2;
					RETURN_IF_FAILED(MFCreateMemoryBuffer(size, &buffer));
					RETURN_IF_FAILED(MFCreateSample(&ownSample));
					RETURN_IF_FAILED(ownSample->AddBuffer(buffer.get()));
				}

				MFT_OUTPUT_DATA_BUFFER output{};
				output.dwStreamID = 0;
				output.pSample = ownSample.get();
				DWORD status = 0;
				auto hr = _mft->ProcessOutput(0, 1, &output, &status);
				if (output.pEvents)
				{
					output.pEvents->Release();
				}

				if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
					return S_OK;

				if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
				{
					RETURN_IF_FAILED(SetOutputNV12());
					continue;
				}
				RETURN_IF_FAILED(hr);

				if (output.pSample)
				{
					CopyOut(output.pSample);
					if (mftProvides)
					{
						output.pSample->Release();
					}
				}
			}
		}

		void CopyOut(IMFSample* sample)
		{
			INT64 time = 0;
			sample->GetSampleTime(&time);

			wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
			if (FAILED(sample->GetBufferByIndex(0, &buffer)))
				return;

			auto width = _visibleWidth & ~1u;
			auto height = _visibleHeight & ~1u;
			if (!width || !height)
				return;

			BYTE* src = nullptr;
			LONG pitch = 0;
			DWORD length = 0;
			bool locked2D = false;
			wil::com_ptr_nothrow<IMF2DBuffer> buffer2D;
			if (SUCCEEDED(buffer->QueryInterface(IID_PPV_ARGS(&buffer2D))) && SUCCEEDED(buffer2D->Lock2D(&src, &pitch)))
			{
				locked2D = true;
				buffer->GetCurrentLength(&length);
			}
			else
			{
				DWORD max = 0;
				if (FAILED(buffer->Lock(&src, &max, &length)))
					return;
				pitch = (LONG)_stride;
			}

			if (pitch <= 0)
				pitch = (LONG)_stride;
			auto planeHeight = _codedHeight ? _codedHeight : height;
			// Guard against buffers smaller than we think (some drivers pack planes tighter).
			if (length && (UINT64)pitch * planeHeight * 3 / 2 > length)
			{
				planeHeight = height;
			}

			DecodedFrame frame;
			frame.width = width;
			frame.height = height;
			frame.timestamp = time;
			frame.data.resize((size_t)width * height * 3 / 2);
			auto dstY = frame.data.data();
			auto dstUV = dstY + (size_t)width * height;
			auto srcUV = src + (size_t)pitch * planeHeight;
			for (UINT32 y = 0; y < height; y++)
			{
				memcpy(dstY + (size_t)y * width, src + (size_t)y * pitch, width);
			}
			for (UINT32 y = 0; y < height / 2; y++)
			{
				memcpy(dstUV + (size_t)y * width, srcUV + (size_t)y * pitch, width);
			}

			if (locked2D)
				buffer2D->Unlock2D();
			else
				buffer->Unlock();

			std::lock_guard<std::mutex> lock(_lock);
			while (_frames.size() >= 4)
			{
				_frames.pop_front(); // consumer is behind: keep latency low
			}
			_frames.push_back(std::move(frame));
		}

		wil::com_ptr_nothrow<IMFTransform> _mft;
		bool _mfStarted = false;
		UINT32 _codedWidth = 0;
		UINT32 _codedHeight = 0;
		UINT32 _visibleWidth = 0;
		UINT32 _visibleHeight = 0;
		UINT32 _stride = 0;
		std::mutex _lock;
		std::deque<DecodedFrame> _frames;
	};

	std::mutex g_vcamLock;
	wil::com_ptr_nothrow<IMFVirtualCamera> g_vcam;
	bool g_vcamMfStarted = false;
}

extern "C"
{
	void* __stdcall lc_decoder_create()
	{
		CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		auto decoder = new (std::nothrow) H264Decoder();
		if (!decoder)
			return nullptr;
		if (FAILED(decoder->Initialize()))
		{
			delete decoder;
			return nullptr;
		}
		return decoder;
	}

	int __stdcall lc_decoder_decode(void* handle, const BYTE* data, int length, INT64 timestamp)
	{
		if (!handle || !data || length <= 0)
			return E_INVALIDARG;
		return static_cast<H264Decoder*>(handle)->Decode(data, (DWORD)length, timestamp);
	}

	int __stdcall lc_decoder_receive(void* handle, BYTE* dst, int capacity, int* width, int* height, INT64* timestamp)
	{
		if (!handle)
			return E_INVALIDARG;
		return static_cast<H264Decoder*>(handle)->Receive(dst, capacity, width, height, timestamp);
	}

	void __stdcall lc_decoder_flush(void* handle)
	{
		if (handle)
			static_cast<H264Decoder*>(handle)->Flush();
	}

	void __stdcall lc_decoder_destroy(void* handle)
	{
		delete static_cast<H264Decoder*>(handle);
	}

	int __stdcall lc_vcam_start(const wchar_t* friendlyName)
	{
		std::lock_guard<std::mutex> lock(g_vcamLock);
		if (g_vcam)
			return S_OK;

		CoInitializeEx(nullptr, COINIT_MULTITHREADED);
		if (!g_vcamMfStarted)
		{
			auto hr = MFStartup(MF_VERSION);
			if (FAILED(hr))
				return hr;
			g_vcamMfStarted = true;
		}

		auto clsid = GUID_ToStringW(CLSID_VCam, false);
		wil::com_ptr_nothrow<IMFVirtualCamera> vcam;
		auto hr = MFCreateVirtualCamera(
			MFVirtualCameraType_SoftwareCameraSource,
			MFVirtualCameraLifetime_Session,
			MFVirtualCameraAccess_CurrentUser,
			friendlyName && *friendlyName ? friendlyName : L"LinkCam",
			clsid.c_str(),
			nullptr,
			0,
			&vcam);
		if (FAILED(hr))
			return hr;

		hr = vcam->Start(nullptr);
		if (FAILED(hr))
		{
			vcam->Remove();
			return hr;
		}
		g_vcam = vcam;
		return S_OK;
	}

	int __stdcall lc_vcam_stop()
	{
		std::lock_guard<std::mutex> lock(g_vcamLock);
		if (!g_vcam)
			return S_OK;
		// Remove (not Shutdown) - see VCamSample notes.
		auto hr = g_vcam->Remove();
		g_vcam.reset();
		return hr;
	}

	// 1 if the media source COM class is registered in HKLM (regsvr32 was run), else 0.
	int __stdcall lc_vcam_is_registered()
	{
		auto clsid = GUID_ToStringW(CLSID_VCam, false);
		std::wstring path = L"Software\\Classes\\CLSID\\" + clsid + L"\\InprocServer32";
		HKEY key = nullptr;
		if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, path.c_str(), 0, KEY_READ, &key) != ERROR_SUCCESS)
			return 0;
		RegCloseKey(key);
		return 1;
	}
}
