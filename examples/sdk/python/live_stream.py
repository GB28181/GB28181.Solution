#!/usr/bin/env python3
import argparse
import json

from gb28181_client import Gb28181Client


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://127.0.0.1:18082")
    parser.add_argument("--channel-id", default="34020000001310000001")
    args = parser.parse_args()

    client = Gb28181Client(args.base_url)
    client.login()
    live = client.start_live(args.channel_id)
    data = live.get("data", {})
    session_id = data.get("sessionid")
    stream = f"{int(data.get('ssrc', 0)):08X}"
    print("live:", json.dumps(live, ensure_ascii=False))
    try:
        print("play:", json.dumps(client.play_url(stream), ensure_ascii=False))
    finally:
        if session_id:
            print("stop:", json.dumps(client.stop_live(args.channel_id, session_id), ensure_ascii=False))


if __name__ == "__main__":
    main()
