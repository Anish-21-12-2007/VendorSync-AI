/// <reference types="vite/client" />
import contract from '../../services.ini?raw';

const address = Object.fromEntries(contract.split(/\r?\n/).filter(line => line.includes('=')).map(line => line.split('=')));
if (address.host !== '127.0.0.1') throw new Error('IPv4 loopback required');
const base = 'http://' + address.host + ':';
export const API_BASE = base + address.backend;
export const PORTALS_URL = base + address.portals;
