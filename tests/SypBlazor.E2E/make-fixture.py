#!/usr/bin/env python3
"""Create a synthetic Fog and login in a caller-owned isolated directory."""
from pathlib import Path
import json
import sys
import xml.etree.ElementTree as ET

root = Path(sys.argv[1]).resolve()
app = root / 'app'
data = root / 'data'
assert app.is_dir() and (app / 'wwwroot' / 'Ontology.xml').is_file()
data.mkdir(exist_ok=False)
(data / 'db').mkdir()
rdf = 'http://www.w3.org/1999/02/22-rdf-syntax-ns#'
o = 'http://fogid.net/o/'
ET.register_namespace('rdf', rdf)
ET.register_namespace('o', o)
fog = ET.Element('{' + rdf + '}RDF', owner='e2e-operator', prefix='e2e-', counter='100')
for record_id, name, description, other in (
    ('e2e-alice', 'E2E Alice', 'InitialDescription', 'e2e-bob'),
    ('e2e-bob', 'E2E Bob', 'OtherDescription', None),
):
    person = ET.SubElement(fog, '{' + o + '}person', {'{' + rdf + '}about': record_id})
    ET.SubElement(person, '{' + o + '}name', {'{http://www.w3.org/XML/1998/namespace}lang': 'ru'}).text = name
    ET.SubElement(person, '{' + o + '}description', {'{http://www.w3.org/XML/1998/namespace}lang': 'ru'}).text = description
    if other:
        ET.SubElement(person, '{' + o + '}knows', {'{' + rdf + '}resource': other})
ET.ElementTree(fog).write(data / 'source.fog', encoding='utf-8', xml_declaration=True)
config = ET.Element('config')
ET.SubElement(config, 'database', connectionstring='rr:' + str(data / 'db') + '/')
ET.SubElement(config, 'LoadFog', write='yes').text = str(data / 'source.fog')
ET.ElementTree(config).write(app / 'wwwroot' / 'config.xml', encoding='utf-8', xml_declaration=True)
users = ET.Element('users')
user = ET.SubElement(users, 'user')
for tag, value in [('name', 'e2e-operator'), ('password', 'browser-e2e-only'), ('role', 'Administrator')]:
    ET.SubElement(user, tag).text = value
ET.ElementTree(users).write(app / 'wwwroot' / 'users.xml', encoding='utf-8', xml_declaration=True)
(app / 'appsettings.json').write_text(json.dumps({
    'AllowedHosts': '*', 'App': {'header': 'SypBlazor E2E', 'subheader': 'Synthetic Fog only',
    'start_page': 'e2e-alice', 'title': 'SypBlazor E2E', 'logo': '', 'icon': '',
    'background': '', 'useshakhmat': 'false', 'fam': 'false'}}, ensure_ascii=False), encoding='utf-8')
print('Synthetic test fixture created:', data / 'source.fog')
