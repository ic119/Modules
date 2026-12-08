using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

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

        // sticky로 Post된 이벤트의 최신 페이로드. 구독 전에 도착한 이벤트(예: SDK 초기화 완료)를 나중에 구독하는 쪽에 전달하기 위해 보관한다.
        // 페이로드가 null인 이벤트도 보관할 수 있도록 값을 클래스로 감싼다.
        private static readonly ConcurrentDictionary<string, StickyValue> _stickyValues = new ConcurrentDictionary<string, StickyValue>();

        private sealed class StickyValue
        {
            public readonly string Payload;

            public StickyValue(string _payload)
            {
                Payload = _payload;
            }
        }
        #endregion

        #region LifeCycle
        // Enter Play Mode Options에서 Reload Domain을 끄면 이전 플레이에서 등록한 구독자가 남는다. 파괴된 오브젝트를 가리킬 수 있으므로 초기화한다.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            _subscribers.Clear();
            _stickyValues.Clear();
        }
        #endregion

        #region Method (이벤트 방식)
        /// <summary>
        /// _eventName 이벤트의 구독자를 추가한다. 구독자는 메인 스레드에서 호출된다.
        /// 이 이벤트가 이미 sticky로 Post된 적이 있고 _replaySticky가 true이면, 보관된 최신 페이로드를 이 구독자에게만 한 번 전달한다.
        /// 구독과 Post가 동시에 일어나는 아주 짧은 구간에서는 같은 페이로드가 두 번 전달될 수 있다(유실은 없다, at-least-once).
        /// </summary>
        public static void Subscribe(string _eventName, Action<string> _handler, bool _replaySticky = true)
        {
            if (string.IsNullOrEmpty(_eventName) || _handler == null)
            {
                return;
            }

            // 순서가 중요하다: 구독자를 먼저 등록한 뒤 sticky를 읽는다. Post는 sticky를 먼저 저장한 뒤 구독자를 읽으므로 둘 사이에서 이벤트가 유실되지 않는다.
            _subscribers.AddOrUpdate(_eventName, _handler, (key, current) => current + _handler);

            if (_replaySticky && _stickyValues.TryGetValue(_eventName, out StickyValue sticky))
            {
                string payload = sticky.Payload;
                MainThreadQueue.Enqueue(() =>
                {
                    // 예약 이후 구독자의 소유 오브젝트가 파괴됐으면 호출하지 않는다.
                    if (CanRun(_handler, null, false))
                    {
                        _handler(payload);
                    }
                });
            }
        }

        /// <summary>Subscribe로 추가한 구독자를 제거한다. 마지막 구독자가 빠지면 이벤트 항목도 함께 제거한다.</summary>
        public static void Unsubscribe(string _eventName, Action<string> _handler)
        {
            if (string.IsNullOrEmpty(_eventName) || _handler == null)
            {
                return;
            }

            // 다른 스레드가 먼저 값을 바꾸면 비교 후 갱신/제거가 실패하므로, 최신 값을 다시 읽어 재시도한다.
            while (_subscribers.TryGetValue(_eventName, out Action<string> current))
            {
                Action<string> next = current - _handler;

                if (next == null)
                {
                    // 키와 값이 모두 같을 때만 지우는 원자적 제거. (ICollection<KeyValuePair>.Remove는 값까지 비교한다.)
                    ICollection<KeyValuePair<string, Action<string>>> entries = _subscribers;

                    if (entries.Remove(new KeyValuePair<string, Action<string>>(_eventName, current)))
                    {
                        return;
                    }
                }
                else if (_subscribers.TryUpdate(_eventName, next, current))
                {
                    return;
                }
            }
        }

        /// <summary>
        /// SDK 콜백에서 호출하는 진입점. 어느 스레드에서든 호출할 수 있다.
        /// 구독자 호출은 메인 스레드로 넘어가며, 구독자가 없으면 전달하지 않고 false를 반환한다.
        /// _sticky가 true이면 최신 페이로드를 보관해 두었다가 이후 Subscribe하는 구독자에게 전달한다(SDK 초기화 완료처럼 한 번만 오는 상태성 이벤트용).
        /// 구독자가 없어서 false를 반환하더라도 sticky 보관은 이루어진다. 같은 이벤트를 다시 Post하면 보관값이 최신 값으로 교체된다.
        /// </summary>
        public static bool Post(string _eventName, string _payload = null, bool _sticky = false)
        {
            if (string.IsNullOrEmpty(_eventName))
            {
                return false;
            }

            // 순서가 중요하다: sticky를 먼저 저장한 뒤 구독자를 읽는다. (Subscribe는 반대로 구독자를 먼저 등록한 뒤 sticky를 읽는다.)
            if (_sticky)
            {
                _stickyValues[_eventName] = new StickyValue(_payload);
            }

            if (!_subscribers.TryGetValue(_eventName, out Action<string> current) || current == null)
            {
                return false;
            }

            MainThreadQueue.Enqueue(() =>
            {
                // 큐에서 꺼내는 시점의 구독자를 사용한다(예약 이후 해지된 구독자는 호출되지 않는다).
                if (_subscribers.TryGetValue(_eventName, out Action<string> handlers) && handlers != null)
                {
                    InvokeAll(_eventName, handlers, _payload);
                }
            });

            return true;
        }

        /// <summary>
        /// 구독자를 하나씩 호출한다. 멀티캐스트 델리게이트를 그대로 Invoke하면 앞의 구독자가 예외를 던질 때 뒤의 구독자가 실행되지 않으므로,
        /// 각 구독자를 따로 try/catch해서 한 구독자의 예외가 다른 구독자를 막지 않게 한다.
        /// </summary>
        private static void InvokeAll(string _eventName, Action<string> _handlers, string _payload)
        {
            foreach (Delegate handler in _handlers.GetInvocationList())
            {
                Action<string> action = (Action<string>)handler;

                // 소유 오브젝트(MonoBehaviour 등)가 파괴된 구독자는 호출하지 않고 구독도 해제한다. (해제를 잊은 구독자가 쌓이는 것을 막는다.)
                if (!CanRun(action, null, false))
                {
                    Unsubscribe(_eventName, action);
                    continue;
                }

                try
                {
                    action(_payload);
                }
                catch (Exception e)
                {
                    UnityEngine.Debug.LogError($"[SDKCallbackBridge] '{_eventName}' 구독자 실행 중 예외: {e}");
                }
            }
        }
        #endregion

        #region Method (래핑 방식)
        // Wrap된 콜백은 SDK가 호출한 시점이 아니라 큐에서 꺼내져 실행되는 시점에 소유 오브젝트가 아직 살아 있는지 확인한다.
        // - 자동 검사: _callback.Target이 UnityEngine.Object(예: MonoBehaviour의 메서드를 그대로 넘긴 경우)이고 파괴됐으면 실행하지 않는다.
        //   지역 변수를 캡처한 람다는 Target이 컴파일러가 만든 클로저라서 이 검사로는 소유 오브젝트를 알 수 없다.
        // - 명시 검사: _owner를 받는 오버로드는 _owner가 파괴됐으면 실행하지 않는다. 람다에는 이쪽을 쓴다.
        private static bool CanRun(Delegate _callback, UnityEngine.Object _owner, bool _hasOwner)
        {
            if (_hasOwner && _owner == null)
            {
                return false;
            }

            return !(_callback.Target is UnityEngine.Object target && target == null);
        }

        private static Action CreateWrapper(Action _callback, UnityEngine.Object _owner, bool _hasOwner)
        {
            if (_callback == null)
            {
                return null;
            }

            return () => MainThreadQueue.Enqueue(() =>
            {
                if (CanRun(_callback, _owner, _hasOwner))
                {
                    _callback();
                }
            });
        }

        private static Action<T> CreateWrapper<T>(Action<T> _callback, UnityEngine.Object _owner, bool _hasOwner)
        {
            if (_callback == null)
            {
                return null;
            }

            return arg => MainThreadQueue.Enqueue(() =>
            {
                if (CanRun(_callback, _owner, _hasOwner))
                {
                    _callback(arg);
                }
            });
        }

        private static Action<T1, T2> CreateWrapper<T1, T2>(Action<T1, T2> _callback, UnityEngine.Object _owner, bool _hasOwner)
        {
            if (_callback == null)
            {
                return null;
            }

            return (arg1, arg2) => MainThreadQueue.Enqueue(() =>
            {
                if (CanRun(_callback, _owner, _hasOwner))
                {
                    _callback(arg1, arg2);
                }
            });
        }

        /// <summary>
        /// SDK에 넘길 콜백을 감싼다. 반환된 콜백은 어느 스레드에서 불려도 _callback을 메인 스레드에서 실행한다.
        /// _callback이 파괴된 UnityEngine.Object의 메서드이면 실행하지 않는다. 람다를 넘길 때는 소유 오브젝트를 받는 오버로드를 쓴다.
        /// </summary>
        public static Action Wrap(Action _callback)
        {
            return CreateWrapper(_callback, null, false);
        }

        /// <summary>_owner가 콜백 실행 시점에 파괴되어 있으면 실행하지 않는 Wrap. 람다 콜백에 사용한다.</summary>
        public static Action Wrap(UnityEngine.Object _owner, Action _callback)
        {
            return CreateWrapper(_callback, _owner, true);
        }

        /// <summary>인자 1개짜리 SDK 콜백을 감싼다. 인자는 호출 시점의 값 그대로 메인 스레드로 전달된다.</summary>
        public static Action<T> Wrap<T>(Action<T> _callback)
        {
            return CreateWrapper(_callback, null, false);
        }

        /// <summary>_owner가 콜백 실행 시점에 파괴되어 있으면 실행하지 않는, 인자 1개짜리 Wrap.</summary>
        public static Action<T> Wrap<T>(UnityEngine.Object _owner, Action<T> _callback)
        {
            return CreateWrapper(_callback, _owner, true);
        }

        /// <summary>인자 2개짜리 SDK 콜백을 감싼다. (예: 성공 여부 + 메시지)</summary>
        public static Action<T1, T2> Wrap<T1, T2>(Action<T1, T2> _callback)
        {
            return CreateWrapper(_callback, null, false);
        }

        /// <summary>_owner가 콜백 실행 시점에 파괴되어 있으면 실행하지 않는, 인자 2개짜리 Wrap.</summary>
        public static Action<T1, T2> Wrap<T1, T2>(UnityEngine.Object _owner, Action<T1, T2> _callback)
        {
            return CreateWrapper(_callback, _owner, true);
        }
        #endregion

        #region Method (정리)
        /// <summary>등록된 구독자와 보관된 sticky 이벤트를 모두 제거한다. 이미 큐에 들어간 작업은 구독자가 없으면 호출되지 않는다.</summary>
        public static void Clear()
        {
            _subscribers.Clear();
            _stickyValues.Clear();
        }

        /// <summary>_eventName의 보관된 sticky 값을 지운다(예: 로그아웃 시 이전 로그인 결과가 재전달되지 않도록). 지워졌으면 true.</summary>
        public static bool ClearSticky(string _eventName)
        {
            return !string.IsNullOrEmpty(_eventName) && _stickyValues.TryRemove(_eventName, out _);
        }
        #endregion
    }
}
