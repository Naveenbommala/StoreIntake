"""Independent fixture-only oracle. Not a replacement for the C# test suite."""
import json
from pathlib import Path
from datetime import date, datetime, time, timedelta
from zoneinfo import ZoneInfo

root = Path(__file__).resolve().parents[1]
config = json.loads((root / 'data/capacity-config.json').read_text())
messages = json.loads((root / 'data/order-messages.json').read_text())
stores = {x['storeId']: x for x in config['stores']}
carriers = {x['carrierCode']: x for x in config['carriers']}
seen, versions, active = set(), {}, {}
results = []
for m in messages:
    p = m['payload']
    mid, oid, ver = m['messageId'], m['orderId'], m['version']
    store = stores.get(p['storeId'])
    d = p['shipDate']
    if store is None or any(i['qty'] <= 0 for i in p['items']):
        status, reasons = 'Invalid', ['Unknown store', 'Items require a SKU and positive quantity']
    elif mid in seen:
        status, reasons = 'Duplicate', []
    elif ver <= versions.get(oid, 0):
        seen.add(mid)
        status, reasons = 'Stale', []
    else:
        seen.add(mid)
        versions[oid] = ver
        schedule = max((s for s in store['baseSchedules'] if s['effectiveFrom'] <= d), key=lambda s:s['effectiveFrom'])
        cap = schedule['days'][date.fromisoformat(d).strftime('%A')]
        cap = next((o for o in store['overrides'] if o['date'] == d), cap)
        shut = any(s['date'] == d for s in store['shutOffs'])
        max_orders, max_items = (0, 0) if shut else (cap['maxOrders'], cap['maxItems'])
        key = (p['storeId'], d)
        existing = [qty for order, (k,qty) in active.items() if order != oid and k == key]
        qty = sum(i['qty'] for i in p['items'])
        carrier = carriers.get(p['carrier'])
        reasons = []
        if len(existing) >= max_orders: reasons.append('NO_ORDER_CAPACITY')
        if sum(existing)+qty > max_items: reasons.append('NO_ITEM_CAPACITY')
        if carrier is None or p['carrier'] not in store['carriers'] or d in carrier['blackoutDates']:
            reasons.append('CARRIER_UNAVAILABLE')
        if carrier:
            pickup = datetime.combine(date.fromisoformat(d), time.fromisoformat(carrier['pickupWindow']['start']))
            cutoff = (pickup - timedelta(minutes=carrier['fulfillmentBufferMinutes'])).replace(tzinfo=ZoneInfo(store['timeZone']))
            if datetime.fromisoformat(m['sentAt'].replace('Z','+00:00')) > cutoff: reasons.append('PAST_CUTOFF')
        if shut: reasons.append('STORE_SHUT_OFF')
        status = 'Rejected' if reasons else 'Accepted'
        if not reasons: active[oid] = (key,qty)
    results.append((mid,status,reasons))
    print(f'{mid}: {status} {", ".join(reasons)}')
assert [r[1] for r in results] == ['Accepted','Duplicate','Accepted','Stale','Accepted','Rejected','Rejected','Rejected','Accepted','Rejected','Rejected','Accepted','Rejected','Accepted','Invalid','Rejected']
assert [r[2] for r in results] == [[],[],[],[],[],['NO_ORDER_CAPACITY'],['PAST_CUTOFF'],['NO_ORDER_CAPACITY','NO_ITEM_CAPACITY','STORE_SHUT_OFF'],[],['CARRIER_UNAVAILABLE'],['PAST_CUTOFF'],[],['NO_ITEM_CAPACITY'],[],['Unknown store','Items require a SKU and positive quantity'],['NO_ORDER_CAPACITY','NO_ITEM_CAPACITY']]
load = [qty for key,qty in active.values() if key == ('101','2026-11-23')]
assert (len(load),sum(load)) == (3,10)
print('Fixture oracle: 16 outcomes match; store 101 / 2026-11-23 load = 3 orders, 10 items.')
