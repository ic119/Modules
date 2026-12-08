using System;
using System.Collections.Concurrent;

namespace Incheol.Threading
{
    /// <summary>
    /// 외부 SDK가 임의의 스레드에서 호출하는 콜백을 메인 스레드로 넘겨 구독자에게 전달하는 브리지.
    /// 흐름: [SDK 스레드] Post(이벤트명, 페이로드) 또는 Wrap한 콜백 → MainThreadQueue.Enqueue → [메인] 프레임 예산 안에서 구독자 실행.
    /// 사용법
    ///   1) 이벤트 방식: SDKCallbackBridge.Subscribe("OnLogin", handler); SDK 콜백 안에서 SDKCallbackBridge.Post("OnLogin", json);
    ///   2) 래핑 방식:   sdk.Login(SDKCallbackBridge.Wrap&lt;LoginResult&gt;(result => ...));  // SDK에는 스레드 안전한 콜백이 전달된다.
    /// 구독자와 Wrap된 콜백은 항상 메인 스레드에서 실행되므로 Unity API를 자유롭게 쓸 수 있다.
    /// 참고: WebGL의 SendMessage처럼 이미 메인 스레드에서 호출되는 경로는 이 브리지가 필요 없다.
    /// </summary>
    public static class SDKCallbackBridge
    {
        #region Variable
        // 이벤트명 → 구독자(멀티캐스트). 구독/해지는 어느 스레드에서든 안전하도록 AddOrUpdate로 갱신한다.
        private static readonly ConcurrentDictionary<string, Action<string>> _subscribers = new ConcurrentDictionary<string, Action<string>>();
        #endregion

        #region LifeCycle
        // Enter Play Mode Options에서 Reload Domain을 끄면 이전 플레이에서 등록한 구독자가 남는다. 파괴된 오브젝트를 가리킬 수 있으므로 초기화한다.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            _subscribers.Clear();
        }
        #endregion

        #region Method (이벤트 방식)
        /// <summary>_eventName 이벤트의 구독자를 추가한다. 구독자는 메인 스레드에서 호출된다.</summary>
        public static void Subscribe(string _eventName, Action<string> _handler)
        {
            if (string.IsNullOrEmpty(_eventName) || _handler == null)
            {
                return;
            }

            _subscribers.AddOrUpdate(_eventName, _handler, (key, current) => current + _handler);
        }

        /// <summary>Subscribe로 추가한 구독자를 제거한다. 마지막 구독자가 빠지면 항목에는 null이 남는다(Post 시 호출되지 않는다).</summary>
        public static void Unsubscribe(string _eventName, Action<string> _handler)
        {
            if (string.IsNullOrEmpty(_eventName) || _handler == null)
            {
                return;
            }

            // 구독자가 없는 이벤트에는 항목을 새로 만들지 않는다.
            if (_subscribers.ContainsKey(_eventName))
            {
                _subscribers.AddOrUpdate(_eventName, (Action<string>)null, (key, current) => current - _handler);
            }
        }

        /// <summary>
        /// SDK 콜백에서 호출하는 진입점. 어느 스레드에서든 호출할 수 있다.
        /// 구독자 호출은 메인 스레드로 넘어가며, 구독자가 없으면 아무 일도 하지 않고 false를 반환한다.
        /// </summary>
        public static bool Post(string _eventName, string _payload = null)
        {
            if (string.IsNullOrEmpty(_eventName) || !_subscribers.ContainsKey(_eventName))
            {
                return false;
            }

            MainThreadQueue.Enqueue(() =>
            {
                // 큐에서 꺼내는 시점의 구독자를 사용한다(예약 이후 해지된 구독자는 호출되지 않는다).
                if (_subscribers.TryGetValue(_eventName, out Action<string> handlers))
                {
                    handlers?.Invoke(_payload);
                }
            });

            return true;
        }
        #endregion

        #region Method (래핑 방식)
        /// <summary>SDK에 넘길 콜백을 감싼다. 반환된 콜백은 어느 스레드에서 불려도 _callback을 메인 스레드에서 실행한다.</summary>
        public static Action Wrap(Action _callback)
        {
            if (_callback == null)
            {
                return null;
            }

            return () => MainThreadQueue.Enqueue(_callback);
        }

        /// <summary>인자 1개짜리 SDK 콜백을 감싼다. 인자는 호출 시점의 값 그대로 메인 스레드로 전달된다.</summary>
        public static Action<T> Wrap<T>(Action<T> _callback)
        {
            if (_callback == null)
            {
                return null;
            }

            return arg => MainThreadQueue.Enqueue(() => _callback(arg));
        }

        /// <summary>인자 2개짜리 SDK 콜백을 감싼다. (예: 성공 여부 + 메시지)</summary>
        public static Action<T1, T2> Wrap<T1, T2>(Action<T1, T2> _callback)
        {
            if (_callback == null)
            {
                return null;
            }

            return (arg1, arg2) => MainThreadQueue.Enqueue(() => _callback(arg1, arg2));
        }
        #endregion

        #region Method (정리)
        /// <summary>등록된 구독자를 모두 제거한다. 이미 큐에 들어간 작업은 구독자가 없으면 호출되지 않는다.</summary>
        public static void Clear()
        {
            _subscribers.Clear();
        }
        #endregion
    }
}
