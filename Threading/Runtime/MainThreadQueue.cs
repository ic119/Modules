using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using UnityEngine;

namespace Incheol.Threading
{
    /// <summary>
    /// 백그라운드 스레드의 작업을 메인 스레드로 넘겨 실행하되, 한 프레임에 쓰는 시간(프레임 예산)을 제한하는 싱글톤.
    /// Enqueue는 어느 스레드에서 불러도 안전하다(ConcurrentQueue). 남은 작업은 다음 프레임으로 이월된다.
    /// 인스턴스(GameObject)는 BeforeSceneLoad에서 메인 스레드가 자동 생성하며 씬이 바뀌어도 유지된다.
    /// </summary>
    public class MainThreadQueue : MonoBehaviour
    {
        #region Variable
        private const string GameObjectName = "[MainThreadQueue]";

        private static readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

        // 큐 대기 개수. ConcurrentQueue.Count는 비용이 있어 별도 카운터를 둔다.
        private static int _pendingCount;

        private static MainThreadQueue _instance;

        // 프레임 예산 설정. 인스턴스는 런타임에 자동 생성되어 인스펙터로 미리 조정할 수 없으므로, 어느 시점에서든 코드로 설정할 수 있게 static으로 둔다.
        // 값은 메인 스레드의 Update가 읽고 다른 스레드에서 쓸 수도 있어 volatile로 둔다.
        private const float DefaultBudgetMilliseconds = 2f;
        private const int DefaultMaxActionsPerFrame = 0;

        private static volatile float _budgetMilliseconds = DefaultBudgetMilliseconds;
        private static volatile int _maxActionsPerFrame = DefaultMaxActionsPerFrame;

        // 종료 중에는 새 작업을 받지 않는다. 종료 도중 실행되는 작업이 이미 파괴된 오브젝트를 건드리는 것을 막는다.
        private static volatile bool _isQuitting;

        private readonly Stopwatch _stopwatch = new Stopwatch();
        #endregion

        #region Property
        /// <summary>인스턴스. 메인 스레드에서만 접근할 수 있다(필요하면 생성한다). Enqueue에는 인스턴스가 필요 없다.</summary>
        public static MainThreadQueue Instance
        {
            get
            {
                if (_instance == null)
                {
                    CreateInstance();
                }

                return _instance;
            }
        }

        /// <summary>아직 실행되지 않고 대기 중인 작업 수.</summary>
        public static int PendingCount => Volatile.Read(ref _pendingCount);

        /// <summary>프레임당 처리 예산(ms). 기본 2. 0 이하면 시간 제한 없음. 인스턴스 생성 전에도 설정할 수 있다.</summary>
        public static float BudgetMilliseconds
        {
            get => _budgetMilliseconds;
            set => _budgetMilliseconds = value;
        }

        /// <summary>프레임당 최대 처리 개수. 기본 0. 0 이하면 개수 제한 없음. 인스턴스 생성 전에도 설정할 수 있다.</summary>
        public static int MaxActionsPerFrame
        {
            get => _maxActionsPerFrame;
            set => _maxActionsPerFrame = value;
        }
        #endregion

        #region LifeCycle
        // Enter Play Mode Options에서 Reload Domain을 끄면 static 상태가 플레이 간에 남는다.
        // 이전 세션에서 예약한 작업이 다음 플레이에서 실행되지 않도록 가장 이른 시점에 초기화한다.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Clear();
            _pendingCount = 0;
            _isQuitting = false;

            // 도메인 리로드를 끄면 이 메서드가 플레이마다 다시 실행되므로, 구독이 쌓이지 않게 먼저 해제하고 다시 등록한다.
            Application.quitting -= OnQuitting;
            Application.quitting += OnQuitting;
            _budgetMilliseconds = DefaultBudgetMilliseconds;
            _maxActionsPerFrame = DefaultMaxActionsPerFrame;
            _instance = null;
        }

        private static void OnQuitting()
        {
            _isQuitting = true;
            Clear();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            CreateInstance();
        }

        private static void CreateInstance()
        {
            if (_instance != null)
            {
                return;
            }

            GameObject go = new GameObject(GameObjectName);
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<MainThreadQueue>();
        }

        private void Awake()
        {
            // 인스턴스가 둘이 되지 않도록 중복은 제거한다.
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                _instance = null;
            }
        }

        private void Update()
        {
            ProcessQueue();
        }
        #endregion

        #region Method
        /// <summary>_action을 메인 스레드에서 실행하도록 예약한다. 어느 스레드에서든 호출할 수 있다.</summary>
        public static void Enqueue(Action _action)
        {
            if (_action == null || _isQuitting)
            {
                return;
            }

            // 카운트를 먼저 올린다. 큐에 넣은 직후 소비 쪽이 꺼내 내리면 PendingCount가 순간적으로 음수가 될 수 있기 때문이다.
            Interlocked.Increment(ref _pendingCount);
            _queue.Enqueue(_action);
        }

        /// <summary>예약된 작업을 모두 버린다.</summary>
        public static void Clear()
        {
            while (_queue.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _pendingCount);
            }
        }

        private void ProcessQueue()
        {
            bool hasTimeLimit = _budgetMilliseconds > 0f;
            bool hasCountLimit = _maxActionsPerFrame > 0;
            int processed = 0;

            _stopwatch.Restart();

            while (_queue.TryDequeue(out Action action))
            {
                Interlocked.Decrement(ref _pendingCount);
                processed++;

                try
                {
                    action();
                }
                catch (Exception e)
                {
                    // 한 작업의 예외가 뒤의 작업까지 막지 않게 한다.
                    UnityEngine.Debug.LogError($"[MainThreadQueue] Enqueue된 작업 실행 중 예외: {e}");
                }

                // 최소 1개는 항상 처리한 뒤 검사하므로, 한 작업이 예산보다 길어도 큐가 굶지 않는다.
                if (hasCountLimit && processed >= _maxActionsPerFrame)
                {
                    break;
                }

                if (hasTimeLimit && _stopwatch.Elapsed.TotalMilliseconds >= _budgetMilliseconds)
                {
                    break;
                }
            }

            _stopwatch.Stop();
        }
        #endregion
    }
}
