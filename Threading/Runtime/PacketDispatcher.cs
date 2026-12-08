using System;
using System.Collections.Concurrent;

namespace Incheol.Threading
{
    /// <summary>
    /// 수신한 패킷을 패킷 ID별 핸들러로 분배하는 유틸.
    /// 흐름: [네트워크 스레드] Dispatch(id, payload) → 파싱 → MainThreadQueue.Enqueue(핸들러) → [메인] 프레임 예산 안에서 핸들러 실행.
    /// Register/Unregister/Dispatch는 어느 스레드에서든 호출할 수 있다.
    /// 핸들러는 항상 메인 스레드에서 실행되므로 핸들러 안에서는 Unity API를 자유롭게 쓸 수 있다.
    /// 파서는 Dispatch를 호출한 스레드에서 실행되므로 Unity API를 쓰면 안 된다.
    /// </summary>
    public static class PacketDispatcher
    {
        #region Variable
        // 패킷 ID → (페이로드를 받아 메인 스레드 실행용 작업을 만들어 주는 함수). 파싱은 이 함수 안에서 호출 스레드가 수행한다.
        private static readonly ConcurrentDictionary<int, Action<byte[]>> _routes = new ConcurrentDictionary<int, Action<byte[]>>();
        #endregion

        #region Method
        /// <summary>원본 바이트를 그대로 받는 핸들러를 등록한다. 같은 ID가 이미 있으면 교체된다.</summary>
        public static void Register(int _packetId, Action<byte[]> _handler)
        {
            if (_handler == null)
            {
                return;
            }

            _routes[_packetId] = payload => MainThreadQueue.Enqueue(() => _handler(payload));
        }

        /// <summary>
        /// 파서로 payload를 T로 변환한 뒤 핸들러에 넘기는 타입 핸들러를 등록한다. 같은 ID가 이미 있으면 교체된다.
        /// 파싱은 Dispatch를 호출한 스레드에서, 핸들러는 메인 스레드에서 실행된다. 파싱이 실패하면 에러 로그만 남기고 핸들러는 호출하지 않는다.
        /// </summary>
        public static void Register<T>(int _packetId, Func<byte[], T> _parser, Action<T> _handler)
        {
            if (_parser == null || _handler == null)
            {
                return;
            }

            _routes[_packetId] = payload =>
            {
                T packet;

                try
                {
                    packet = _parser(payload);
                }
                catch (Exception e)
                {
                    LogError($"패킷 {_packetId} 파싱 실패: {e}");
                    return;
                }

                MainThreadQueue.Enqueue(() => _handler(packet));
            };
        }

        /// <summary>_packetId에 등록된 핸들러를 제거한다. 제거되었으면 true.</summary>
        public static bool Unregister(int _packetId)
        {
            return _routes.TryRemove(_packetId, out _);
        }

        /// <summary>등록된 핸들러를 모두 제거한다.</summary>
        public static void Clear()
        {
            _routes.Clear();
        }

        /// <summary>
        /// 패킷을 해당 ID의 핸들러로 분배한다. 어느 스레드에서든 호출할 수 있다.
        /// 등록되지 않은 ID이면 경고 대신 에러 로그를 남기고 false를 반환한다.
        /// </summary>
        public static bool Dispatch(int _packetId, byte[] _payload)
        {
            if (!_routes.TryGetValue(_packetId, out Action<byte[]> route))
            {
                LogError($"핸들러가 등록되지 않은 패킷 ID: {_packetId}");
                return false;
            }

            route(_payload);
            return true;
        }

        // 로그는 Unity API이므로 어느 스레드에서 불려도 안전하도록 메인 스레드에서 남긴다.
        private static void LogError(string _message)
        {
            MainThreadQueue.Enqueue(() => UnityEngine.Debug.LogError($"[PacketDispatcher] {_message}"));
        }
        #endregion
    }
}
