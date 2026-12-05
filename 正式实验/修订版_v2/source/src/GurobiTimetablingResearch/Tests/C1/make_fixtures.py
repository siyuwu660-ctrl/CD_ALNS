"""Generate normalized synthetic inputs and fixed event witnesses for the C1 production gates."""

import argparse
import csv
import io
import json
import zipfile
from pathlib import Path


def fixture(directory: Path, headers: dict, label: str, slow: tuple, fast: tuple,
            modes: tuple, tracks: tuple, headways: list, expected: bool,
            endpoint_pair: bool = False, input_preflight_only: bool = False) -> None:
    """Write a two-train case and its expected acceptance; all headways are explicit fixture records."""
    out = directory / label
    out.mkdir(parents=True, exist_ok=False)
    tables = {name: [] for name in headers}
    tables['!计算目标区段'] = [[1, 'A-B'], [2, 'B-C']]
    tables['区间'] = [['A-B', 'A', 'B', '上行', '双线', 1], ['B-C', 'B', 'C', '上行', '双线', 1]]
    tables['车站'] = [['A'], ['B'], ['C']]
    tables['运行标尺'] = [['r', section, 100, 0, 0, 100, 0, 0] for section in ('A-B', 'B-C')]
    tables['间隔时间'] = headways
    visits = []
    for train_index, (middle_times, stopped, track) in enumerate(zip((slow, fast), modes, tracks), 1):
        arrival, departure = middle_times
        stations = ['A', 'B', 'C'] if not endpoint_pair else (['A', 'B'] if train_index == 1 else ['B', 'C'])
        for order, station in enumerate(stations, 1):
            is_origin, is_destination = order == 1, order == len(stations)
            selected_stop = stopped if station == 'B' else True
            if station == 'A':
                arr = dep = arrival - 100
            elif station == 'C':
                arr = dep = departure + 100
            else:
                arr, dep = arrival, departure
            selected = track if station == 'B' else str(train_index)
            previous = None if is_origin else stations[order-2]+'-'+station
            following = None if is_destination else station+'-'+stations[order]
            incoming = (8+2*train_index) if station == 'B' else 100*train_index+4
            outgoing = (9+2*train_index) if station == 'B' else 100*train_index+1
            tables['列车'].append([train_index, 'T'+str(train_index), '客车', order, station, previous,
                None if is_origin else int(arr), None if is_destination else int(dep), 1, 1,
                '是' if selected_stop else '否', 0, '必停' if selected_stop else '禁停', 0,
                2000 if selected_stop and not (is_origin or is_destination) else 0,
                None if is_origin else 'r', None, 0, 0, 0, 86399, 0, 86399])
            if not (is_origin or is_destination):
                # Waiting after a demonstrated overtake may exceed 100 s; all ordinary stops in these fixtures last 100 s or less.
                tables['无待避停站时间'].append([train_index, order, station, 0, 100 if selected_stop else 0])
            tables['列车停站股道' if selected_stop else '列车通过股道'].append([train_index, order, station, selected])
            if [station, selected] not in tables['股道']:
                tables['股道'].append([station, selected])
            if previous:
                tables['进路'].append([incoming, station, previous, selected, '接车' if selected_stop else '通过接车'])
            if following:
                tables['进路'].append([outgoing, station, following, selected, '发车' if selected_stop else '通过发车'])
            visits.append(dict(id=f'train-{train_index}-stop-{order}', train=train_index, station=station,
                track=selected, stop=selected_stop, arrival=arr, departure=dep, incoming=incoming if previous else None,
                outgoing=outgoing if following else None))
    if label == '03_stop_pass':
        # Keep the complete macro route-domain lower bound zero; only the saved selected routes conflict.
        tables['进路'].append([93, 'B', 'B-C', '1', '通过发车'])
    for name, contents in tables.items():
        with (out / (name+'.csv')).open('w', newline='', encoding='utf-8-sig') as stream:
            writer = csv.writer(stream)
            writer.writerow(headers[name])
            writer.writerows(contents)
    # A zero denotes train 1 leading train 2; the overtake reverses only on B-C.
    orders = {} if endpoint_pair else {'A-B::1::2': 0, 'B-C::1::2': int(label=='05_overtake')}
    (out/'case.json').write_text(json.dumps(dict(name=label, expected=expected, orders=orders, visits=visits,
        inputPreflightOnly=input_preflight_only),
        ensure_ascii=False, indent=2), encoding='utf-8')


def main() -> None:
    """Read only normalized input headers from the server archive and create each synthetic case once."""
    parser = argparse.ArgumentParser()
    parser.add_argument('archive', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    with zipfile.ZipFile(args.archive) as archive:
        headers = {}
        for name in archive.namelist():
            if name.startswith('data/SMALL_5S_30T_ONEWAY_V3/') and name.endswith('.csv'):
                raw = archive.read(name)
                try:
                    contents = raw.decode('utf-8-sig')
                except UnicodeDecodeError:
                    contents = raw.decode('gb18030')
                headers[Path(name).stem] = next(csv.reader(io.StringIO(contents)))
    def add(label, slow, fast, modes, tracks, rules, expected, endpoint_pair=False, input_preflight_only=False):
        """Apply one case to the shared normalized table schema."""
        fixture(args.output, headers, label, slow, fast, modes, tracks, rules, expected, endpoint_pair, input_preflight_only)
    add('01_stop_stop', (1000,1100), (1100,1200), (True,True), ('1','1'), [[11,12,420]], False)
    add('02_pass_pass', (1100,1100), (1100,1100), (False,False), ('1','1'), [[10,12,60]], False)
    add('03_stop_pass', (1000,1100), (1100,1100), (True,False), ('1','1'), [[11,13,60]], False)
    # The first dataset has an invalid production precondition. The second explicitly records both directions.
    add('04_input_asymmetric', (1100,1100), (1100,1100), (True,True), ('1','1'), [[10,13,60]], False, True, True)
    add('04_terminal_origin', (1100,1100), (1100,1100), (True,True), ('1','1'),
        [[10,13,60], [13,10,0]], False, True)
    add('05_overtake', (1100,1500), (1300,1300), (True,False), ('2','1'),
        [[10,12,60],[12,10,300],[13,11,60],[11,13,300]], True)
    add('06_parallel', (1100,1100), (1100,1100), (False,False), ('2','1'), [], True)
    for label, gap, expected in [('07a_419',419,False),('07b_420',420,True),
            ('08a_residual',419.9999996,True),('08b_short',419.99,False)]:
        add(label, (1000,1100), (1100+gap,1200+gap), (True,True), ('1','1'), [[11,12,420]], expected)


if __name__ == '__main__':
    main()
