#!/usr/bin/env python3
import argparse
import json

from gb28181_client import Gb28181Client


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://127.0.0.1:18082")
    parser.add_argument("--device-id", default="34020000001320000001")
    args = parser.parse_args()

    client = Gb28181Client(args.base_url)
    client.login()
    print("device:", json.dumps(client.wait_device(args.device_id), ensure_ascii=False))
    print("catalog:", json.dumps(client.catalog_query(args.device_id), ensure_ascii=False))
    print("channels:", json.dumps(client.channels(args.device_id), ensure_ascii=False))
    print("info:", json.dumps(client.device_info(args.device_id), ensure_ascii=False))


if __name__ == "__main__":
    main()
