using System;
using System.Collections.Generic;
using PBOProtocol;

namespace PPOBot
{
    /// <summary>
    /// A* on tile coordinates using <see cref="GameClient.IsWalkableStep"/> (from loaded <c>.blaze</c>; respects one-way ledges).
    /// </summary>
    public sealed class PboPathfinding
    {
        private static readonly GameDirection[] Directions =
        {
            GameDirection.Up,
            GameDirection.Down,
            GameDirection.Left,
            GameDirection.Right
        };

        private readonly global::PBOProtocol.GameClient _client;
        private readonly Random _rand;

        private sealed class Node
        {
            public int X;
            public int Y;
            public int Distance;
            public int Score;
            public Node Parent;
            public GameDirection FromDirection;
            public int DirectionChangeCount;
            public uint Hash => (uint)X * 0x7FFFU + (uint)Y;

            public Node(int x, int y)
            {
                X = x;
                Y = y;
            }

            public Node(int x, int y, GameDirection direction)
            {
                X = x;
                Y = y;
                FromDirection = direction;
            }
        }

        public PboPathfinding(global::PBOProtocol.GameClient client, Random rand)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _rand = rand ?? new Random();
        }

        public bool MoveTo(int destinationX, int destinationY, string reason)
        {
            Node node = FindPath(_client.GetPlayerTileX(), _client.GetPlayerTileY(), destinationX, destinationY);
            if (node == null)
                return false;

            var directions = new Stack<GameDirection>();
            while (node.Parent != null)
            {
                directions.Push(node.FromDirection);
                node = node.Parent;
            }

            while (directions.Count > 0)
                _client.SendMovement(directions.Pop());

            return true;
        }

        /// <summary>
        /// Compute A* to <paramref name="destinationX"/>, <paramref name="destinationY"/> and send only the first step.
        /// If the direct goal is unreachable, tries axis-aligned legs (same row, then same column) so perimeter targets
        /// still get a progress step. Returns false if no path; callers with no loaded map should fall back to greedy steps.
        /// </summary>
        public bool TryStepOnceToward(int destinationX, int destinationY)
        {
            int px = _client.GetPlayerTileX();
            int py = _client.GetPlayerTileY();
            if (px == destinationX && py == destinationY)
                return false;

            Node goal = FindPath(px, py, destinationX, destinationY);
            if (goal == null || goal.Parent == null)
            {
                goal = FindPath(px, py, destinationX, py);
                if (goal == null || goal.Parent == null)
                    goal = FindPath(px, py, px, destinationY);
                if (goal == null || goal.Parent == null)
                    return false;
            }

            GameDirection first = default;
            for (Node n = goal; n.Parent != null; n = n.Parent)
                first = n.FromDirection;

            _client.SendMovement(first);
            return true;
        }

        /// <summary>
        /// Random legal orthogonal step (walkable edge). Use after repeated stationary ticks so greedy/A* do not hammer
        /// a blocked direction (e.g. server collision not in .blaze, or one-way edge).
        /// </summary>
        public bool TryRandomEscapeStep()
        {
            int px = _client.GetPlayerTileX();
            int py = _client.GetPlayerTileY();
            GameDirection[] opts = new GameDirection[4];
            int n = 0;
            foreach (GameDirection d in Directions)
            {
                int nx = px, ny = py;
                d.ApplyToCoords(ref nx, ref ny);
                if (_client.IsWalkableStep(px, py, nx, ny))
                    opts[n++] = d;
            }
            if (n == 0) return false;
            _client.SendMovement(opts[_rand.Next(n)]);
            return true;
        }

        /// <summary>
        /// Like <see cref="TryRandomEscapeStep"/> but only steps whose destination tile lies in the inclusive
        /// rectangle — keeps 501 grind “unstick” from wandering toward the nurse corridor.
        /// When <paramref name="allowUnboundedFallback"/> is true and no bounded step exists, falls back to
        /// <see cref="TryRandomEscapeStep"/> (full map). When false, returns false so the caller can try A*/greedy
        /// instead — avoids e.g. 506 grind on the west edge of a small rect where the only .blaze-walkable
        /// lateral is outside the configured box and the server rejects it, causing endless LEFT + map+sync.
        /// </summary>
        public bool TryRandomEscapeStepBounded(int minX, int maxX, int minY, int maxY, bool allowUnboundedFallback = true)
        {
            if (minX > maxX || minY > maxY) return TryRandomEscapeStep();

            int px = _client.GetPlayerTileX();
            int py = _client.GetPlayerTileY();
            GameDirection[] opts = new GameDirection[4];
            int n = 0;
            foreach (GameDirection d in Directions)
            {
                int nx = px, ny = py;
                d.ApplyToCoords(ref nx, ref ny);
                if (!_client.IsWalkableStep(px, py, nx, ny)) continue;
                if (nx < minX || nx > maxX || ny < minY || ny > maxY) continue;
                opts[n++] = d;
            }
            if (n == 0)
            {
                if (!allowUnboundedFallback) return false;
                return TryRandomEscapeStep();
            }
            _client.SendMovement(opts[_rand.Next(n)]);
            return true;
        }

        public bool MoveToSameCell(string reason)
        {
            foreach (GameDirection direction in Directions)
            {
                int x = _client.CurrentPosX;
                int y = _client.CurrentPosY;
                direction.ApplyToCoords(ref x, ref y);
                _client.SendMovement(direction);
                _client.SendMovement(direction.Opposite());
            }

            return true;
        }

        private Node FindPath(int fromX, int fromY, int toX, int toY)
        {
            var openList = new Dictionary<uint, Node>();
            var closedList = new HashSet<uint>();

            var start = new Node(fromX, fromY);
            openList.Add(start.Hash, start);

            while (openList.Count > 0)
            {
                Node current = GetBestNode(openList.Values, toX, toY);
                int distance = DistanceBetween(current.X, current.Y, toX, toY);
                if (distance == 0)
                    return current;

                openList.Remove(current.Hash);
                closedList.Add(current.Hash);

                foreach (Node node in GetNeighbors(current))
                {
                    if (closedList.Contains(node.Hash))
                        continue;

                    node.Parent = current;
                    node.Distance = current.Distance + 1;

                    node.DirectionChangeCount = current.DirectionChangeCount;
                    if (node.FromDirection != current.FromDirection)
                        node.DirectionChangeCount += 1;
                    int g = node.Distance + node.DirectionChangeCount / 4;
                    int h = DistanceBetween(node.X, node.Y, toX, toY);
                    node.Score = g + h;

                    if (!openList.ContainsKey(node.Hash))
                        openList.Add(node.Hash, node);
                    else if (openList[node.Hash].Score > node.Score)
                    {
                        openList.Remove(node.Hash);
                        openList.Add(node.Hash, node);
                    }
                }
            }

            return null;
        }

        private List<Node> GetNeighbors(Node node)
        {
            var neighbors = new List<Node>();

            foreach (GameDirection direction in Directions)
            {
                int destinationX = node.X;
                int destinationY = node.Y;
                direction.ApplyToCoords(ref destinationX, ref destinationY);

                if (!_client.IsWalkableStep(node.X, node.Y, destinationX, destinationY))
                    continue;

                neighbors.Add(new Node(destinationX, destinationY, direction));
            }

            return neighbors;
        }

        /// <summary>
        /// Break equal <c>f</c> scores deterministically (lower <c>h</c>, lower <c>g</c>, then lexicographic tile).
        /// Random ties caused east/west ping-pong on 506 when the graph had symmetric costs (e.g. 26,34 ↔ 27,34).
        /// </summary>
        private static Node GetBestNode(IEnumerable<Node> nodes, int goalX, int goalY)
        {
            Node best = null;
            foreach (Node node in nodes)
            {
                if (best == null || node.Score < best.Score)
                {
                    best = node;
                    continue;
                }

                if (node.Score > best.Score)
                    continue;

                int hNode = DistanceBetween(node.X, node.Y, goalX, goalY);
                int hBest = DistanceBetween(best.X, best.Y, goalX, goalY);
                if (hNode < hBest) { best = node; continue; }
                if (hNode > hBest) continue;
                if (node.Distance < best.Distance) { best = node; continue; }
                if (node.Distance > best.Distance) continue;
                if (node.X < best.X || (node.X == best.X && node.Y < best.Y))
                    best = node;
            }

            return best;
        }

        private static int DistanceBetween(int x1, int y1, int x2, int y2)
        {
            return Math.Abs(x1 - x2) + Math.Abs(y1 - y2);
        }
    }
}
