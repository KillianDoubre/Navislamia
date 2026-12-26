"""Export the auction house catalogue to DevConsole/auction-catalog.73.json.

What the official AuctionManager reads at runtime besides the auctions themselves:

- Categories: AuctionCategoryResource (category_id, sub_category_id, item_group, item_class; -1 = none/any), the
  same 38 rows as the 7.3 client's db_auctioncategoryresource.rdb (128-byte header, u32 count, 24-byte records).
- Items: for every item the 7.3 client knows (its db_item.rdb), the name id and the English in-game name
  (StringResource_EN by code), which the keyword search matches (StructItem::GetNameInGame, case-insensitive), and
  the group/class the categories classify.

Usage: python tools/export_auction_catalog.py --client-items db_item.rdb
"""
import argparse
import csv
import json
import os

import client73_ids

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DATA = os.environ.get('NAVIS_DATA', os.path.join(ROOT, 'data'))
SQL = os.path.join(DATA, 'sqlserver', 'Arcadia')
EPIC7 = os.path.join(DATA, 'epic7')
OUT = os.path.join(ROOT, 'DevConsole', 'auction-catalog.73.json')
csv.field_size_limit(10 ** 9)


def rows(path):
    with open(path, encoding='utf-8') as stream:
        return list(csv.DictReader(stream))


def automatic_auctions(names, allowed):
    """The 9.4 AutoAuctionResource rows, an item the 7.3 client does not know left out like the other items."""
    return [{'Id': int(r['id']), 'ItemCode': int(r['item_id']),
             'SellerName': names.get(r['auctionseller_id'], '@AUCTION'), 'Price': int(r['price']),
             'SecrouteOnly': r['secroute_apply'] == '1', 'LocalFlag': int(r['local_flag']),
             'EnrollmentTime': r['auction_enrollment_time'].replace(' ', 'T'),
             'Repeat': r['repeat_apply'] == '1', 'RepeatDays': int(r['repeat_term']),
             'DurationType': int(r['auctiontime_type'])}
            for r in rows(os.path.join(SQL, 'AutoAuctionResource.csv'))
            if int(r['item_id']) in allowed]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--client-items', required=True, help='db_item.rdb of the 7.3 client (tools/extract_client.py)')
    allowed = client73_ids.item_ids(parser.parse_args().client_items)
    categories = [{'CategoryId': int(r['category_id']), 'SubCategoryId': int(r['sub_category_id']),
                   'NameId': int(r['name_id']), 'ItemGroup': int(r['item_group']), 'ItemClass': int(r['item_class'])}
                  for r in rows(os.path.join(SQL, 'AuctionCategoryResource.csv')) if r['local_flag'] in ('0', '')]
    names = {r['code']: r['value'] for r in rows(os.path.join(SQL, 'StringResource_EN.csv'))}
    items = []
    for r in rows(os.path.join(EPIC7, 'ItemResource.csv')):
        code = int(r['id'])
        if code not in allowed:
            continue
        items.append({'Code': code, 'NameId': int(r['name_id'] or 0), 'Name': names.get(r['name_id'], ''),
                      'Group': int(r['group'] or 0), 'Class': int(r['class'] or 0)})
    items.sort(key=lambda item: item['Code'])
    with open(OUT, 'w', encoding='utf-8') as stream:
        json.dump({'AuctionCatalog': {'Categories': categories, 'Items': items,
                                     'AutomaticAuctions': automatic_auctions(names, allowed)}}, stream, ensure_ascii=False,
                  separators=(',', ':'))
    named = sum(1 for i in items if i['Name'])
    print(f'{os.path.basename(OUT)}: {len(categories)} categories, {len(items)} items ({named} named)')


if __name__ == '__main__':
    main()
