# Incheol Threading

백그라운드 스레드의 결과를 메인 스레드로 안전하게 넘기는 유틸 모음. 외부 의존성 없음.

```
[백그라운드/외부 스레드]                         [메인 스레드]
AsyncLoadProcessor  (파일 읽기 + 파싱) ─┐
PacketDispatcher    (ID 라우팅 + 파싱) ─┼─▶ MainThreadQueue ─▶ Update에서 프레임 예산 안에 실행
SDKCallbackBridge   (SDK 콜백)         ─┘
```

네임스페이스: `Incheol.Threading`

## 설치

`Packages/manifest.json`의 `dependencies`에 추가:

```json
"com.incheol.threading": "https://github.com/ic119/Modules.git?path=/com.incheol.threading#v1.0.0"
```

## 사용

```csharp
using Incheol.Threading;

// 메인 스레드로 작업 넘기기 (어느 스레드에서나 호출 가능)
MainThreadQueue.Enqueue(() => Debug.Log("main thread"));

// 프레임 예산 조정 (기본 2ms)
MainThreadQueue.Instance.BudgetMilliseconds = 4f;

// 백그라운드 로딩 + 파싱 → 콜백은 메인 스레드
AsyncLoadProcessor.LoadTextAsync(path, json => JsonUtility.FromJson<Config>(json), cfg => Apply(cfg));

// 패킷 분배
PacketDispatcher.Register<LoginPacket>(1, bytes => Parse(bytes), p => OnLogin(p));
PacketDispatcher.Dispatch(1, bytes); // 네트워크 스레드에서 호출

// SDK 콜백
SDKCallbackBridge.Subscribe("OnLogin", json => { });
SDKCallbackBridge.Post("OnLogin", json);          // SDK 스레드에서 호출
sdk.Login(SDKCallbackBridge.Wrap<LoginResult>(r => { })); // 콜백 래핑
```

## 주의

- 백그라운드에서 실행되는 읽기/파서 함수에서는 Unity API를 호출할 수 없다.
- WebGL은 단일 스레드라 `AsyncLoadProcessor`의 `Task.Run`이 이득이 없다.
- Android StreamingAssets 같은 `File` API로 못 읽는 경로는 지원하지 않는다.
