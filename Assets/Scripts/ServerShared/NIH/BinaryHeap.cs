using System;
using System.Collections.Generic;

namespace DataStructures.ViliWonka.Heap
{
    public abstract class BinaryHeap<T>
    {
        private readonly bool _isMax;
        private float[] _heap;
        private T[] _objs;
        private readonly Dictionary<T, int> _indices;
        private int _count;

        protected BinaryHeap(bool isMax, int capacity)
        {
            _isMax = isMax;
            int size = Math.Max(1, capacity);
            _heap = new float[size + 1];
            _objs = new T[size + 1];
            _indices = new Dictionary<T, int>(size);
        }

        public int Count => _count;

        public void PushObj(T obj, float h)
        {
            if (_count == _heap.Length - 1)
            {
                int next = (_heap.Length - 1) * 2;
                Array.Resize(ref _heap, next + 1);
                Array.Resize(ref _objs, next + 1);
            }
            _count++;
            _heap[_count] = h;
            _objs[_count] = obj;
            _indices[obj] = _count;
            BubbleUp(_count);
        }

        public T PopObj()
        {
            if (_count == 0) throw new ArgumentException("Heap is empty!");
            T result = _objs[1];
            _indices.Remove(result);
            if (_count > 1)
            {
                _heap[1] = _heap[_count];
                _objs[1] = _objs[_count];
                _indices[_objs[1]] = 1;
            }
            _objs[_count] = default;
            _count--;
            if (_count > 1) BubbleDown(1);
            return result;
        }

        public void SetValue(T obj, float h)
        {
            if (!_indices.TryGetValue(obj, out int index)) return;
            float prev = _heap[index];
            _heap[index] = h;
            if (Higher(h, prev)) BubbleUp(index);
            else if (Higher(prev, h)) BubbleDown(index);
        }

        public IEnumerable<T> FlushResult()
        {
            while (_count > 0) yield return PopObj();
        }

        private bool Higher(float a, float b) => _isMax ? a > b : a < b;

        private void Swap(int a, int b)
        {
            (_heap[a], _heap[b]) = (_heap[b], _heap[a]);
            (_objs[a], _objs[b]) = (_objs[b], _objs[a]);
            _indices[_objs[a]] = a;
            _indices[_objs[b]] = b;
        }

        private void BubbleUp(int i)
        {
            for (int p = i >> 1; p > 0 && Higher(_heap[i], _heap[p]); i = p, p = i >> 1)
                Swap(p, i);
        }

        private void BubbleDown(int i)
        {
            while (true)
            {
                int l = i << 1;
                if (l > _count) break;
                int r = l | 1;
                int best = r <= _count && Higher(_heap[r], _heap[l]) ? r : l;
                if (!Higher(_heap[best], _heap[i])) break;
                Swap(i, best);
                i = best;
            }
        }
    }

    public sealed class MaxHeap<T> : BinaryHeap<T>
    {
        public MaxHeap(int capacity = 2048) : base(true, capacity) { }
    }

    public sealed class MinHeap<T> : BinaryHeap<T>
    {
        public MinHeap(int capacity = 2048) : base(false, capacity) { }
    }
}
