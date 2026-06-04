using System;

namespace PBOProtocol
{
    public class PboInventoryItem
    {
        public long ItemId { get; }
        public int Quantity { get; }

        public PboInventoryItem(long itemId, int quantity)
        {
            ItemId = itemId;
            Quantity = quantity;
        }
    }
}

